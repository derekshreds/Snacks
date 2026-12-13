package com.snacks.player.tv

import android.graphics.Bitmap
import android.graphics.Canvas
import android.os.Looper
import android.os.SystemClock
import android.view.View
import androidx.activity.ComponentActivity
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.ui.semantics.SemanticsProperties
import androidx.compose.ui.semantics.getOrNull
import androidx.compose.ui.test.SemanticsNodeInteraction
import androidx.compose.ui.test.isFocused
import androidx.compose.ui.test.isRoot
import androidx.compose.ui.test.onFirst
import androidx.compose.ui.test.isPopup
import androidx.compose.ui.test.requestFocus
import androidx.compose.ui.test.hasAnyAncestor
import androidx.compose.ui.test.hasClickAction
import androidx.compose.ui.test.hasTestTag
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.performKeyPress
import androidx.test.core.app.ApplicationProvider
import com.snacks.player.tv.auth.DebugSignIn
import com.snacks.player.tv.playback.PlaybackFlags
import com.snacks.player.tv.ui.SnacksTvApp
import kotlinx.coroutines.cancel
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertTrue
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode
import org.robolectric.shadows.ShadowLog
import java.time.Duration
import java.util.Random
import java.util.concurrent.CopyOnWriteArrayList
import android.view.KeyEvent as AndroidKeyEvent

/**
 * The whole app (SnacksTvApp over an [AwkwardLibrary]) driven by seeded random remote presses: D-pad moves, Select, a held
 * Select, a double Select, held directions and Back, with gaps from none to a second and a half, sometimes before the
 * server has answered. Every few presses each window is drawn. It fails on any exception: thrown on the main thread, on a
 * background thread, or caught by the app's launch policy (LaunchFailures, logged as `SnacksFailure`), printing the seed
 * and every step (with the screen on top and what had focus after each). A seed replays the same presses; the server
 * answers on its own threads, so a replay can take another path where a press races an answer.
 *
 * It also checks navigation itself after every press: never the same screen twice in a row on the back stack; once
 * settled (the server quiet), focus is somewhere, and in the top bar only after Up, Back or a choice in an overlay; while
 * a menu is open (its own window, a filter menu, the account menu), focus is in it. Frames and the main thread's queue
 * take turns, and focus lost is asked for again as the TV does. The app's own paths (a double Select, a recent search,
 * Settings' sections, an episode's player, My List, Continue watching, the overlays, the bar) are tested one by one too.
 *
 * Exit on Home's "Exit Snacks?" would close the activity under the test, so a Select there is sent as Back instead; the PIN
 * path is left out (the profile has no PIN).
 */
@RunWith(RobolectricTestRunner::class)
@Config(qualifiers = "w960dp-h540dp-xhdpi")
@GraphicsMode(GraphicsMode.Mode.NATIVE)
class NavigationFuzzTest {

    @get:Rule
    // Effects resume on the main thread, as on the TV (the default test dispatcher resumes them on whichever thread
    // answered, OkHttp's, where the app never runs its screens' code).
    @OptIn(androidx.compose.ui.test.ExperimentalTestApi::class)
    val compose = createAndroidComposeRule<ComponentActivity>(kotlinx.coroutines.test.StandardTestDispatcher())

    /** Where a walk starts: Home, or a page a debug launch opens over it (played when [play]). */
    enum class Start(val item: Int? = null, val screen: String? = null, val play: Boolean = false) {
        HOME,
        FILM(item = 1),
        LONG_TITLE(item = 2),
        ZERO_LENGTH(item = 3),
        UNAVAILABLE(item = 4),
        SHOW(item = 20),
        EMPTY_SHOW(item = 30),
        ODD_SHOW(item = 31),
        EPISODE(item = 26),
        ORPHAN_EPISODE(item = 27),
        BROKEN_PAGE(item = 5),
        EMPTY_ANSWER(item = 6),
        NOT_JSON(item = 7),
        NULL_FIELDS(item = 8),
        WRONG_TYPES(item = 9),
        ALBUM(item = 40),
        EMPTY_ALBUM(item = 46),
        SILENT_ALBUM(item = 47),
        ARTIST(item = 50),
        LONELY_ARTIST(item = 51),
        NOW_PLAYING(item = 40, play = true),
        SEARCH(screen = "search"),
        SETTINGS(screen = "settings"),
        PLAY_FILM(item = 1, play = true),
        PLAY_ZERO_LENGTH(item = 3, play = true),
        PLAY_EPISODE(item = 26, play = true),
        PLAY_UNAVAILABLE(item = 4, play = true),
    }

    private enum class Press { LEFT, RIGHT, UP, DOWN, SELECT, BACK, HOLD_SELECT, DOUBLE_SELECT, HOLD_DIRECTION, WAIT }

    private val shown = mutableStateOf<AppGraph?>(null)
    private val servers = ArrayList<FakeSnacks>()
    private val backgroundFailures = CopyOnWriteArrayList<Pair<String, Throwable>>()
    private var previousHandler: Thread.UncaughtExceptionHandler? = null
    private var wasMuted = false
    private val canvases = HashMap<Long, Pair<Bitmap, Canvas>>()

    /** What the walks reached, across seeds: screens (from the app's screen log) and the server calls behind them. */
    private val reached = sortedSetOf<String>()
    private var totalSteps = 0

    /** The menu window the last Back went to, if it went to one. */
    private var menuBacked: View? = null

    /** The stored sign-in of the last launch (a cold start opens a new graph over it). */
    private var lastStore: MemoryStore? = null

    @Before
    fun setUp() {
        previousHandler = Thread.getDefaultUncaughtExceptionHandler()
        Thread.setDefaultUncaughtExceptionHandler { thread, error -> backgroundFailures += thread.name to error }
        // A test run: nothing may leave the app (a trailer's other app), and playback is muted.
        LeaveApp.noteLaunch(testBuild = true, testExtraPresent = true)
        wasMuted = PlaybackFlags.muted
        PlaybackFlags.apply(testBuild = true, extraPresent = true, extraValue = true)
        compose.mainClock.autoAdvance = false
        // As MainActivity: keys a screen held back go on, once let through, as the remote's keys come in, a press a frame
        // (here between the frames settle() lets pass, where the test's own presses go).
        heldSteps.clear()
        com.snacks.player.tv.ui.HeldKeys.attach(heldKeysGo, nextFrame = { step -> heldSteps.addLast(step) })
        compose.setContent {
            shown.value?.let { graph -> key(graph) { SnacksTvApp(graph) } }
        }
    }

    private val heldKeysGo: (AndroidKeyEvent) -> Unit = { event ->
        // (As MainActivity: a Back to a menu's window in front, else as the activity routes it.)
        if (event.keyCode == AndroidKeyEvent.KEYCODE_BACK) {
            val popup = windows().lastOrNull { it.javaClass.name.endsWith("PopupLayout") }
            if (popup != null) popup.dispatchKeyEvent(event) else backAtPage(event, waitShown = false)
        } else {
            send(event)
        }
    }

    /** Kept keys' next press to let through (HeldKeys), one at each step of [settle]. */
    private val heldSteps = ArrayDeque<Runnable>()

    @After
    fun tearDown() {
        leave()
        com.snacks.player.tv.ui.HeldKeys.detach(heldKeysGo)
        servers.forEach { runCatching { it.close() } }
        canvases.values.forEach { it.first.recycle() }
        Thread.setDefaultUncaughtExceptionHandler(previousHandler)
        PlaybackFlags.apply(testBuild = true, extraPresent = true, extraValue = wasMuted)
    }

    @Test
    fun randomPressesOnHomeItsGridsAndFiltersNeverCrash() {
        walks(listOf(Start.HOME to 101L, Start.HOME to 102L, Start.HOME to 103L, Start.HOME to 104L, Start.HOME to 105L, Start.HOME to 106L), STEPS)
        assertReached("root Home", "grid movie", "grid show", "grid album", "filtered grid", "pushed Detail")
    }

    /**
     * One walk again and again at other timings (SNACKS_FUZZ_REPEAT times; SNACKS_FUZZ_JITTER ms added to each gap at
     * random; SNACKS_FUZZ_WALK as START:SEED, default SHOW:215; SNACKS_FUZZ_BACK_TWICE set: as the Back twice walks). Run on
     * request.
     */
    @Test
    fun oneWalkAgainAtOtherTimings() {
        val times = System.getenv("SNACKS_FUZZ_REPEAT")?.toIntOrNull()
        org.junit.Assume.assumeTrue("set SNACKS_FUZZ_REPEAT to run", times != null)
        val (start, seed) = (System.getenv("SNACKS_FUZZ_WALK") ?: "SHOW:215").split(':').let { Start.valueOf(it[0]) to it[1].toLong() }
        val failed = ArrayList<String>()
        for (n in 1..times!!) {
            try {
                walk(start, seed, STEPS, jitterSeed = n.toLong(), backTwice = System.getenv("SNACKS_FUZZ_BACK_TWICE") != null)
            } catch (failure: Throwable) {
                failed += "run $n: ${failure.message?.take(300)}"
            }
        }
        println("Walk $start $seed, $times runs: ${failed.size} failed\n" + failed.joinToString("\n"))
        assertTrue("failed runs: ${failed.size} of $times\n" + failed.joinToString("\n"), failed.isEmpty())
    }

    @Test
    fun randomPressesOnTitlePagesNeverCrash() {
        val starts = listOf(
            Start.FILM, Start.LONG_TITLE, Start.ZERO_LENGTH, Start.UNAVAILABLE, Start.SHOW, Start.EMPTY_SHOW, Start.ODD_SHOW, Start.EPISODE,
            Start.ORPHAN_EPISODE, Start.BROKEN_PAGE, Start.EMPTY_ANSWER, Start.NOT_JSON, Start.NULL_FIELDS, Start.WRONG_TYPES, Start.FILM, Start.SHOW,
        )
        walks(starts.mapIndexed { i, start -> start to 200L + i }, STEPS / 2)
        assertReached("pushed Detail", "pushed Person", "season")
    }

    @Test
    fun randomPressesOnMusicPagesNeverCrash() {
        val starts = listOf(Start.ALBUM, Start.EMPTY_ALBUM, Start.SILENT_ALBUM, Start.ARTIST, Start.LONELY_ARTIST, Start.NOW_PLAYING, Start.ALBUM, Start.ARTIST)
        walks(starts.mapIndexed { i, start -> start to 300L + i }, STEPS / 2)
        assertReached("pushed Detail", "pushed NowPlaying")
    }

    @Test
    fun randomPressesInSearchAndSettingsNeverCrash() {
        walks(listOf(Start.SEARCH to 401L, Start.SEARCH to 402L, Start.SEARCH to 403L, Start.SETTINGS to 404L, Start.SETTINGS to 405L, Start.SEARCH to 406L), STEPS)
        assertReached("pushed Search", "pushed Settings", "search")
    }

    @Test
    fun randomPressesInThePlayerNeverCrash() {
        val starts = listOf(Start.PLAY_FILM, Start.PLAY_ZERO_LENGTH, Start.PLAY_EPISODE, Start.PLAY_UNAVAILABLE, Start.PLAY_FILM, Start.PLAY_EPISODE)
        walks(starts.mapIndexed { i, start -> start to 500L + i }, STEPS / 2)
        assertReached("pushed Player", "session")
    }

    /**
     * Walks over every kind of screen where each Back that brings a screen back (a page or the player closed) is followed
     * at once by a second Back (checkBackAgain).
     */
    @Test
    fun randomPressesWithBackTwiceAtOnceAfterEveryReturnNeverLoseFocus() {
        val starts = listOf(
            Start.HOME, Start.FILM, Start.SHOW, Start.EPISODE, Start.ALBUM, Start.ARTIST, Start.NOW_PLAYING, Start.SEARCH, Start.SETTINGS,
            Start.PLAY_FILM, Start.PLAY_EPISODE, Start.HOME,
        )
        walks(starts.mapIndexed { i, start -> start to 600L + i }, STEPS / 2, backTwice = true)
        assertReached("back again at once")
    }

    // The whole app, one path at a time (the same app and library as the walks).

    /**
     * Home's footlight moves on the screen only as far as its tile's resting place moves, with the row's scroll as fast as a
     * TV's (about three frames) or a single frame: see [footlightAlongTheLongRow].
     */
    @Test
    fun theFootlightMovesOnlyAsFarAsItsTilesRestingPlaceAtATvsScrollSpeed() {
        footlightAlongTheLongRow(listOf("one frame" to androidx.compose.animation.core.tween(16), "three frames, as the TV" to androidx.compose.animation.core.tween(50)))
    }

    /** The same with slower scrolls: Compose's own, and a slow spring (about 400 ms). */
    @Test
    fun theFootlightMovesOnlyAsFarAsItsTilesRestingPlaceAtSlowerScrollSpeeds() {
        footlightAlongTheLongRow(listOf("Compose's own" to null, "a slow spring" to androidx.compose.animation.core.spring(stiffness = androidx.compose.animation.core.Spring.StiffnessLow)))
    }

    /**
     * The cursor's tick (NavSound): every direction press that moves focus somewhere new ticks once, and one that leaves focus
     * where it is (an edge) never; across Home's rows and top bar, a tab's grid, its filter bar and a filter's menu (a window
     * of its own), a show's page, Search's keyboard and Settings.
     */
    @Test
    fun everyCursorMoveTicksOnceAndAPressThatMovesNothingNever() {
        val faults = ArrayList<String>()
        var presses = 0
        var moves = 0
        fun focusedId(): Int? = compose.onAllNodes(isFocused()).fetchSemanticsNodes(atLeastOneRootRequired = false).lastOrNull()?.id
        fun press(code: Int, where: String) {
            val before = focusedId()
            val ticks = com.snacks.player.tv.ui.NavSound.ticks
            key(code)
            val after = focusedId()
            val ticked = com.snacks.player.tv.ui.NavSound.ticks - ticks
            val moved = before != null && after != null && before != after
            presses++
            if (moved) moves++
            if (ticked != (if (moved) 1 else 0)) faults += "$where ${AndroidKeyEvent.keyCodeToString(code)}: moved=$moved ticked=$ticked (now ${focusLabel()} / ${focusedText()})"
        }
        fun walk(where: String, vararg codes: Int) = codes.forEach { press(it, where) }
        val up = AndroidKeyEvent.KEYCODE_DPAD_UP
        val down = AndroidKeyEvent.KEYCODE_DPAD_DOWN
        val left = AndroidKeyEvent.KEYCODE_DPAD_LEFT
        val right = AndroidKeyEvent.KEYCODE_DPAD_RIGHT

        launch(Start.HOME)
        loaded()
        walk("Home", down, down, down, right, right, right, right, left, left, up, up, up, up, up, right, right, right, left, down, down)
        // A tab's grid, its filter bar and a filter's menu.
        toBar()
        repeat(4) { if (focusedText() != "Movies") key(right) }
        assertEquals("on Movies", "Movies", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        walk("grid", down, down, right, right, right, left, down, up, up, up)
        repeat(6) { if (!onChips()) key(if (focusInBar()) down else up) }
        assertTrue("on the filter bar (${focusedText()})", onChips())
        walk("filter bar", right, right, left, right, right, right, right, right)
        repeat(8) { if (!focusedText().startsWith("Genre") && !focusLabel().startsWith("Genre")) key(left) }
        repeat(8) { if (!focusedText().startsWith("Genre") && !focusLabel().startsWith("Genre")) key(right) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(400)
        val inMenu = compose.onAllNodes(isFocused() and hasAnyAncestor(hasTestTag("filter-menu")), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        assertTrue("Genre's menu is open (${focusedText()})", inMenu)
        walk("filter menu", down, down, down, up, down, down, down, down, down, down, up, up)
        leave()

        launch(Start.SHOW)
        loaded()
        walk("show page", down, down, right, right, left, down, down, down, right, up, up, up, up, up, up)
        leave()

        launch(Start.SEARCH)
        loaded()
        walk("Search", right, right, right, right, down, down, left, left, left, up, up, up, up, down, down, down, down, down)
        leave()

        launch(Start.SETTINGS)
        loaded()
        walk("Settings", down, down, down, down, down, down, right, down, down, left, up, up, up, up, up, up, up, up)

        // Settings › Interface › Navigation sounds off: a move ticks no more; on again, it does.
        val graph = shown.value!!
        compose.runOnUiThread { graph.updateSettings { it.copy(navigationSounds = false) } }
        settle(100)
        var before = com.snacks.player.tv.ui.NavSound.ticks
        key(up)
        key(down)
        assertEquals("no tick with Navigation sounds off", before, com.snacks.player.tv.ui.NavSound.ticks)
        compose.runOnUiThread { graph.updateSettings { it.copy(navigationSounds = true) } }
        settle(100)
        before = com.snacks.player.tv.ui.NavSound.ticks
        key(down)
        assertTrue("ticks again with it on", com.snacks.player.tv.ui.NavSound.ticks > before)

        println("NavigationFuzzTest ticks: $presses presses, $moves moves")
        assertTrue("the walk moved focus (presses $presses, moves $moves)", moves >= 40)
        assertTrue("the walk met edges (presses $presses, moves $moves)", presses - moves >= 5)
        assertTrue("a press and its tick disagree:\n" + faults.joinToString("\n"), faults.isEmpty())
    }

    /**
     * The footlight along Home's long row of sixty films, which scrolls to keep focus in its second slot, for each scroll
     * speed in [speeds]: its centre on the screen traced every 16 ms (and its foot, for Up and Down) for single presses
     * (500 ms apart), presses 250 ms apart and a held key (its repeats 50 ms apart), Right and Left, across the slot and at
     * the row's start and end. Across the slot it moves no more than 2 px in all (the cards slide under it); nowhere does it
     * go away from where it comes to rest and back by more than 2 px; at rest it is on its card.
     */
    private fun footlightAlongTheLongRow(speeds: List<Pair<String, androidx.compose.animation.core.AnimationSpec<Float>?>>) {
        launch(Start.HOME)
        loaded()
        repeat(8) { if (!focusLabel().contains("#0 Film 1000")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on the long row's first card (${focusLabel()})", focusLabel().contains("#0 Film 1000"))
        settle(1000)
        val faults = ArrayList<String>()
        val report = ArrayList<String>()
        fun one(value: Float) = "%.1f".format(value)
        fun cardX(): Float? = compose.onAllNodes(isFocused()).fetchSemanticsNodes(atLeastOneRootRequired = false).lastOrNull()?.boundsInRoot?.center?.x
        fun index(): Int = Regex("#(\\d+) Film").find(focusLabel())?.groupValues?.get(1)?.toIntOrNull() ?: -1
        val xs = ArrayList<Float>()
        val feet = ArrayList<Float>()
        fun frames(count: Int) = repeat(count) {
            settle(16)
            val light = com.snacks.player.tv.ui.home.FootlightProbe.x
            if (!light.isNaN()) {
                xs += light
                feet += com.snacks.player.tv.ui.home.FootlightProbe.foot
            }
        }
        // A press (its release a frame later), then [gapMs] in all before the next.
        fun press(code: Int, gapMs: Int) {
            val down = SystemClock.uptimeMillis()
            send(AndroidKeyEvent(down, down, AndroidKeyEvent.ACTION_DOWN, code, 0))
            frames(1)
            send(AndroidKeyEvent(down, down + 16, AndroidKeyEvent.ACTION_UP, code, 0))
            frames(gapMs / 16 - 1)
        }
        // A key held: its key-down and [repeats] repeats, 50 ms apart (three frames), as a remote sends them, then the release.
        fun held(code: Int, repeats: Int) {
            val down = SystemClock.uptimeMillis()
            for (repeat in 0..repeats) {
                val flags = if (repeat == 1) AndroidKeyEvent.FLAG_LONG_PRESS else 0
                send(AndroidKeyEvent(down, down + repeat * 50L, AndroidKeyEvent.ACTION_DOWN, code, repeat, 0, 0, 0, flags))
                frames(3)
            }
            send(AndroidKeyEvent(down, down + (repeats + 1) * 50L, AndroidKeyEvent.ACTION_UP, code, 0))
        }
        // The trace since the last check, the light then left a second to settle: checked and reported.
        fun verdict(speed: String, what: String, acrossTheSlot: Boolean = false, upDown: Boolean = false) {
            frames(60)
            val trace = xs.toList()
            val foot = feet.toList()
            xs.clear()
            feet.clear()
            if (trace.isEmpty()) {
                faults += "$speed, $what: no light traced"
                return
            }
            val back = awayAndBack(trace)
            val travel = trace.max() - trace.min()
            val footBack = awayAndBack(foot)
            val card = cardX()
            report += "$speed, $what (to card ${index()}): ${trace.size} frames, away and back ${one(back)} px, moved ${one(travel)} px in all" +
                (if (upDown) ", its foot away and back ${one(footBack)} px" else "") + "; at rest ${one(trace.last())}, its card's centre ${card?.let(::one)}\n" +
                "  x: ${trace.joinToString(" ") { one(it) }}" + (if (upDown) "\n  foot: ${foot.joinToString(" ") { one(it) }}" else "")
            if (back > 2f) faults += "$speed, $what: away from where it rests and back by ${one(back)} px"
            if (acrossTheSlot && travel > 2f) faults += "$speed, $what: across the slot it moved ${one(travel)} px"
            if (upDown && footBack > 2f) faults += "$speed, $what: its foot away from where it rests and back by ${one(footBack)} px"
            if (card == null || kotlin.math.abs(trace.last() - card) > 1f) faults += "$speed, $what: at rest at ${one(trace.last())}, its card's centre at ${card?.let(::one)}"
        }
        // To the row's first card, the light settled there (not traced).
        fun toStart() {
            // (Single presses, each after the scroll before it: a held key moves on only as far as a slow scroll has laid the row's cards out.)
            repeat(80) { if (index() > 0) press(AndroidKeyEvent.KEYCODE_DPAD_LEFT, 400) }
            settle(1500)
            frames(1)
            xs.clear()
            feet.clear()
            assertEquals("on the long row's first card (${focusLabel()})", 0, index())
        }
        val right = AndroidKeyEvent.KEYCODE_DPAD_RIGHT
        val left = AndroidKeyEvent.KEYCODE_DPAD_LEFT
        try {
            for ((speed, spec) in speeds) {
                com.snacks.player.tv.ui.ScrollSpeedProbe.spec = spec
                toStart()
                // The row's start: the first card to the second (no scroll; the light glides there).
                frames(1)
                press(right, 500)
                verdict(speed, "the start, Right")
                // Across the slot (the row scrolls, the card's place stays): single presses, presses 250 ms apart, held.
                frames(1)
                repeat(3) { press(right, 500) }
                repeat(3) { press(right, 250) }
                held(right, 5)
                verdict(speed, "across the slot, Right", acrossTheSlot = true)
                frames(1)
                repeat(3) { press(left, 500) }
                repeat(3) { press(left, 250) }
                held(left, 4)
                verdict(speed, "across the slot, Left", acrossTheSlot = true)
                // Back to the first card (the last move crosses the screen).
                frames(1)
                repeat(14) { if (index() > 0) press(left, 500) }
                verdict(speed, "the start, Left")
                // The start at speed: presses 250 ms apart, then held, Right and back.
                frames(1)
                repeat(3) { press(right, 250) }
                verdict(speed, "the start, Right, presses 250 ms apart")
                frames(1)
                repeat(3) { press(left, 250) }
                verdict(speed, "the start, Left, presses 250 ms apart")
                frames(1)
                held(right, 3)
                verdict(speed, "the start, Right held")
                frames(1)
                held(left, 3)
                verdict(speed, "the start, Left held")
                // Up to the row above and back down: the rail scrolls, the light's foot traced too.
                frames(1)
                press(AndroidKeyEvent.KEYCODE_DPAD_UP, 500)
                verdict(speed, "Up to the row above", acrossTheSlot = false, upDown = true)
                frames(1)
                press(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 500)
                verdict(speed, "Down to the long row", acrossTheSlot = false, upDown = true)
                // The row's end (its last cards cross the screen; before them the row scrolls).
                toStart()
                repeat(70) { if (index() in 0..58) press(right, 400) }
                settle(1500)
                frames(1)
                xs.clear()
                feet.clear()
                val last = index()
                assertTrue("on the long row's last card (${focusLabel()})", last >= 50)
                frames(1)
                repeat(8) { press(left, 500) }
                verdict(speed, "the end, Left")
                frames(1)
                repeat(8) { press(right, 250) }
                verdict(speed, "the end, Right, presses 250 ms apart")
                frames(1)
                repeat(8) { press(left, 250) }
                verdict(speed, "the end, Left, presses 250 ms apart")
                frames(1)
                held(right, 9)
                verdict(speed, "the end, Right held")
                frames(1)
                held(left, 7)
                verdict(speed, "the end, Left held")
            }
        } finally {
            com.snacks.player.tv.ui.ScrollSpeedProbe.spec = null
            println("Footlight along the long row:\n${report.joinToString("\n")}")
        }
        assertTrue("the footlight:\n${faults.joinToString("\n")}", faults.isEmpty())
    }

    /**
     * A light's screen position, frame by frame: the most it went away from where it ends ([trace]'s last) after having been
     * nearer (0 when it only ever closes in). Pure.
     */
    private fun awayAndBack(trace: List<Float>): Float {
        if (trace.isEmpty()) return 0f
        val rest = trace.last()
        var nearest = Float.MAX_VALUE
        var worst = 0f
        for (at in trace) {
            val off = kotlin.math.abs(at - rest)
            if (off - nearest > worst) worst = off - nearest
            if (off < nearest) nearest = off
        }
        return worst
    }














    /**
     * The main thread's work as Home's long row scrolls a card at a time (focus in its second slot: the pivot), Right and
     * back Left, single presses (each followed by 20 frames, 320 ms) and held (repeats every 50 ms), at the text size of
     * SNACKS_TEXT_SIZE: per step, its CPU time and what it allocated, and the composables it composed, by name (so the cards
     * composed again besides the one coming on), over SNACKS_ROW_WORK rounds (the first warming up). SNACKS_ROW_TRACE (a
     * folder) records execution samples (every ms) of the single presses and of the holds, for where the time goes.
     * Timing switches from SNACKS_SWITCHES. SNACKS_ROW_DETAIL adds what each step composed (the composables by name, the
     * focusables composed again by label, the states changed and what invalidated each scope): this costs work of its own, so
     * the CPU and allocation figures are taken without it.
     */
    @Test
    fun theMainThreadsWorkAlongARow() = mainThreadsWork(grid = false)

    /** [theMainThreadsWorkAlongARow]'s measure down Movies' grid: from its first line, Down and back Up, four lines a way. */
    @Test
    fun theMainThreadsWorkDownAGrid() = mainThreadsWork(grid = true)

    private fun mainThreadsWork(grid: Boolean) {
        org.junit.Assume.assumeTrue("set SNACKS_ROW_WORK to measure", System.getenv("SNACKS_ROW_WORK") != null)
        val rounds = System.getenv("SNACKS_ROW_WORK")?.toIntOrNull()?.coerceAtLeast(2) ?: 6
        val bean = Class.forName("java.lang.management.ManagementFactory").getMethod("getThreadMXBean").invoke(null)
        val cpuTime = Class.forName("java.lang.management.ThreadMXBean").getMethod("getCurrentThreadCpuTime")
        val allocated = Class.forName("com.sun.management.ThreadMXBean").getMethod("getThreadAllocatedBytes", Long::class.javaPrimitiveType)
        val me = Thread.currentThread().id
        val composed = HashMap<String, Int>()
        var counting = false
        val detail = System.getenv("SNACKS_ROW_DETAIL") != null
        @OptIn(androidx.compose.runtime.InternalComposeTracingApi::class)
        if (detail) androidx.compose.runtime.Composer.setTracer(object : androidx.compose.runtime.CompositionTracer {
            override fun traceEventStart(key: Int, dirty1: Int, dirty2: Int, info: String) {
                if (counting) composed.merge(info, 1, Int::plus)
            }
            override fun traceEventEnd() {}
            override fun isTraceInProgress() = true
        })
        val traceDir = System.getenv("SNACKS_ROW_TRACE")
        val recordingClass = traceDir?.let { Class.forName("jdk.jfr.Recording", true, ClassLoader.getSystemClassLoader()) }
        fun recording(): Any? = recordingClass?.getConstructor()?.newInstance()?.also { recording ->
            recordingClass.getMethod("enable", String::class.java).invoke(recording, "jdk.ObjectAllocationSample")
            val settings = recordingClass.getMethod("enable", String::class.java).invoke(recording, "jdk.ExecutionSample")
            Class.forName("jdk.jfr.EventSettings", true, ClassLoader.getSystemClassLoader()).getMethod("withPeriod", java.time.Duration::class.java).invoke(settings, java.time.Duration.ofMillis(1))
        }
        val results = ArrayList<String>()
        // (Builds that count them: each focusable composed again, by its label.)
        val focusClass = runCatching { Class.forName("com.snacks.player.tv.ui.DebugFocus") }.getOrNull()
        val focusObject = focusClass?.let { runCatching { it.getField("INSTANCE").get(null) }.getOrNull() }
        val countBy = focusClass?.methods?.firstOrNull { it.name == "setComposedBy" }
        val byLabel = HashMap<String, Int>()
        // (What invalidated each scope recomposed: the state, by its class and value.)
        val causes = HashMap<String, Int>()
        @OptIn(androidx.compose.runtime.ExperimentalComposeRuntimeApi::class)
        val observer = object : androidx.compose.runtime.tooling.CompositionObserver {
            override fun onBeginComposition(composition: androidx.compose.runtime.Composition, invalidationMap: Map<androidx.compose.runtime.RecomposeScope, Set<Any>?>) {
                if (!counting) return
                invalidationMap.values.forEach { states ->
                    if (states == null) causes.merge("(no state: a parent or a forced recomposition)", 1, Int::plus)
                    else states.forEach { state -> causes.merge(state.javaClass.simpleName + " " + state.toString().replace(Regex("@[0-9a-f]+"), "").take(90), 1, Int::plus) }
                }
            }
            override fun onEndComposition(composition: androidx.compose.runtime.Composition) {}
        }
        var observed = false
        fun observeScreen() {
            if (observed) return
            val decor = compose.activity.window.decorView
            fun views(view: android.view.View): List<android.view.View> = listOf(view) + ((view as? android.view.ViewGroup)?.let { group -> (0 until group.childCount).flatMap { views(group.getChildAt(it)) } } ?: emptyList())
            val compositions = views(decor).filterIsInstance<androidx.compose.ui.platform.AbstractComposeView>().mapNotNull { view ->
                runCatching { androidx.compose.ui.platform.AbstractComposeView::class.java.getDeclaredField("composition").apply { isAccessible = true }.get(view) }.getOrNull()
            }
            // (And every composition the recomposer knows: each row item is one of its own.)
            val known = androidx.compose.runtime.Recomposer.runningRecomposers.value.flatMap { info ->
                val recomposer = runCatching { info.javaClass.declaredFields.first { it.type == androidx.compose.runtime.Recomposer::class.java }.apply { isAccessible = true }.get(info) }.getOrNull()
                recomposer?.javaClass?.declaredFields?.filter { java.util.List::class.java.isAssignableFrom(it.type) }?.flatMap { field -> runCatching { (field.apply { isAccessible = true }.get(recomposer) as List<*>).filterIsInstance<androidx.compose.runtime.Composition>() }.getOrDefault(emptyList()) }.orEmpty()
            }.distinct()
            results += "OBSERVING ${known.size} compositions the recomposer knows"
            for (wrapped in compositions + known) {
                val original = runCatching { wrapped.javaClass.getDeclaredField("original").apply { isAccessible = true }.get(wrapped) }.getOrNull() ?: wrapped
                @OptIn(androidx.compose.runtime.ExperimentalComposeRuntimeApi::class)
                val handle = runCatching { Class.forName("androidx.compose.runtime.tooling.CompositionObserverKt").getMethod("observe", androidx.compose.runtime.Composition::class.java, androidx.compose.runtime.tooling.CompositionObserver::class.java).invoke(null, original, observer) }
                results += "OBSERVING ${original.javaClass.simpleName}: ${handle.isSuccess} ${handle.exceptionOrNull()?.toString()?.take(120) ?: ""}"
            }
            observed = true
        }
        // (The states each measured step changes: what they are and hold.)
        val changedStates = HashMap<String, Int>()
        val watching = if (!detail) null else androidx.compose.runtime.snapshots.Snapshot.registerApplyObserver { changed, _ ->
            if (counting) changed.forEach { state -> changedStates.merge(state.javaClass.simpleName + " " + state.toString().replace(Regex("@[0-9a-f]+"), "").take(70), 1, Int::plus) }
        }
        fun index(): Int = Regex("#(\\d+) Film").find(focusLabel())?.groupValues?.get(1)?.toIntOrNull() ?: -1
        @OptIn(androidx.compose.foundation.ExperimentalFoundationApi::class)
        val waiting = ArrayList<androidx.compose.foundation.lazy.layout.PrefetchRequest>()
        @OptIn(androidx.compose.foundation.ExperimentalFoundationApi::class)
        val idleScheduler = object : androidx.compose.foundation.lazy.layout.PrefetchScheduler {
            override fun schedulePrefetch(prefetchRequest: androidx.compose.foundation.lazy.layout.PrefetchRequest) { waiting += prefetchRequest }
        }
        // The idle time before a step: the requests waiting run then (their work counted apart).
        val idleCpu = ArrayList<Long>()
        val idleBytes = ArrayList<Long>()
        @OptIn(androidx.compose.foundation.ExperimentalFoundationApi::class)
        fun idle(keep: Boolean) {
            // (Its composables are not the step's.)
            val stepCounting = counting
            counting = false
            val cpu = cpuTime.invoke(bean) as Long
            val bytes = allocated.invoke(bean, me) as Long
            val unlimited = object : androidx.compose.foundation.lazy.layout.PrefetchRequestScope { override fun availableTimeNanos() = Long.MAX_VALUE }
            while (waiting.isNotEmpty()) {
                val request = waiting.removeAt(0)
                var rounds = 0
                while (with(request) { unlimited.execute() } && rounds++ < 8) Unit
            }
            settle(0)
            counting = stepCounting
            if (keep) {
                idleCpu += cpuTime.invoke(bean) as Long - cpu
                idleBytes += allocated.invoke(bean, me) as Long - bytes
            }
        }
        // One step's work: [action], then [frames] frames of 16 ms.
        fun work(frames: Int, action: () -> Unit): Pair<Long, Long> {
            idle(false)
            val cpu = cpuTime.invoke(bean) as Long
            val bytes = allocated.invoke(bean, me) as Long
            action()
            repeat(frames) { settle(16) }
            return (cpuTime.invoke(bean) as Long - cpu) to (allocated.invoke(bean, me) as Long - bytes)
        }
        fun median(values: List<Long>) = values.sorted()[values.size / 2]
        // A single press bucketed: the key and its first frame, frames 2 to 10, frames 11 to 20 (CPU, then allocated).
        val buckets = Array(6) { ArrayList<Long>() }
        fun pressWork(code: Int, keep: Boolean): Pair<Long, Long> {
            val marks = ArrayList<Pair<Long, Long>>()
            fun mark() { marks += (cpuTime.invoke(bean) as Long) to (allocated.invoke(bean, me) as Long) }
            idle(keep)
            mark()
            tap(code)
            settle(16)
            mark()
            repeat(9) { settle(16) }
            mark()
            repeat(10) { settle(16) }
            mark()
            if (keep) for (part in 0..2) {
                buckets[part * 2] += marks[part + 1].first - marks[part].first
                buckets[part * 2 + 1] += marks[part + 1].second - marks[part].second
            }
            return (marks[3].first - marks[0].first) to (marks[3].second - marks[0].second)
        }
        com.snacks.player.tv.PerfSwitches.apply(true, System.getenv("SNACKS_SWITCHES") ?: "")
        // (Builds that keep the next cards ready: their requests run when the main thread is next idle, as on the TV.)
        val prefetchKnob = runCatching { Class.forName("com.snacks.player.tv.ui.PrefetchProbe") }.getOrNull()
        val prefetchObject = prefetchKnob?.let { runCatching { it.getField("INSTANCE").get(null) }.getOrNull() }
        val setPrefetch = prefetchKnob?.methods?.firstOrNull { it.name == "setScheduler" }
        if (System.getenv("SNACKS_NO_PREFETCH") == null) setPrefetch?.invoke(prefetchObject, idleScheduler)
        results += "prefetch: " + if (setPrefetch == null) "none in this build" else if (System.getenv("SNACKS_NO_PREFETCH") != null) "off (SNACKS_NO_PREFETCH)" else "run when the main thread is idle"
        try {
            launch(Start.HOME)
            loaded()
            if (grid) {
                toBar()
                repeat(4) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
                assertEquals("on Movies", "Movies", focusedText())
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                loaded()
                repeat(4) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                assertTrue("on the grid (${focusLabel()})", focusLabel().startsWith("card "))
            } else {
                repeat(8) { if (!focusLabel().contains(" Film 10")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                assertTrue("on the long row (${focusLabel()})", focusLabel().contains(" Film 10"))
                repeat(2) { if (index() < 2) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            }
            val forward = if (grid) AndroidKeyEvent.KEYCODE_DPAD_DOWN else AndroidKeyEvent.KEYCODE_DPAD_RIGHT
            val back = if (grid) AndroidKeyEvent.KEYCODE_DPAD_UP else AndroidKeyEvent.KEYCODE_DPAD_LEFT
            val presses = if (grid) 4 else 6
            settle(1500)
            if (detail) observeScreen()
            for (mode in listOf("single presses", "held")) {
                val cpu = ArrayList<Long>()
                val bytes = ArrayList<Long>()
                var steps = 0
                composed.clear()
                byLabel.clear()
                changedStates.clear()
                causes.clear()
                val recording = if (traceDir != null) recording() else null
                for (round in 0..rounds) {
                    for (code in intArrayOf(forward, back)) {
                        if (round == 1 && code == forward && recording != null) recordingClass!!.getMethod("start").invoke(recording)
                        val measured = round > 0
                        counting = measured
                        if (measured && detail) countBy?.invoke(focusObject, byLabel)
                        if (mode == "single presses") {
                            // Six presses one way, each its own step.
                            repeat(presses) {
                                val (c, b) = pressWork(code, measured)
                                if (measured) { cpu += c; bytes += b; steps++ }
                            }
                        } else {
                            // Held: a key-down and 11 repeats, 50 ms apart (three frames each), then 20 frames; per repeat.
                            val (c, b) = work(20) {
                                val down = SystemClock.uptimeMillis()
                                for (repeat in 0..11) {
                                    send(AndroidKeyEvent(down, down + repeat * 50L, AndroidKeyEvent.ACTION_DOWN, code, repeat, 0, 0, 0, if (repeat == 1) AndroidKeyEvent.FLAG_LONG_PRESS else 0))
                                    repeat(3) { settle(16) }
                                }
                                send(AndroidKeyEvent(down, down + 12 * 50L, AndroidKeyEvent.ACTION_UP, code, 0))
                            }
                            if (measured) { cpu += c / 12; bytes += b / 12; steps += 12 }
                        }
                        counting = false
                        if (detail) countBy?.invoke(focusObject, null)
                        settle(800)
                    }
                }
                if (recording != null) {
                    recordingClass!!.getMethod("stop").invoke(recording)
                    recordingClass.getMethod("dump", java.nio.file.Path::class.java).invoke(recording, java.nio.file.Paths.get(traceDir, (if (grid) "grid-" else "row-") + mode.replace(" ", "-") + ".jfr"))
                    recordingClass.getMethod("close").invoke(recording)
                }
                results += "%s (%d steps): main thread CPU a step median %.2f ms (least %.2f); allocated a step median %d KB".format(
                    mode, steps, median(cpu) / 1e6, cpu.minOrNull()!! / 1e6, median(bytes) / 1024,
                )
                if (mode == "single presses" && idleCpu.isNotEmpty()) results += "single presses: idle work before a step (the next cards made ready) median CPU %.2f ms, allocated %d KB".format(median(idleCpu) / 1e6, median(idleBytes) / 1024)
                if (mode == "single presses") results += "single presses by frame (median CPU ms, allocated KB): the key and its first frame %.2f, %d; frames 2-10 %.2f, %d; frames 11-20 %.2f, %d".format(
                    median(buckets[0]) / 1e6, median(buckets[1]) / 1024, median(buckets[2]) / 1e6, median(buckets[3]) / 1024, median(buckets[4]) / 1e6, median(buckets[5]) / 1024,
                )
                if (detail) results += "%s: composables composed a step %.1f".format(mode, composed.values.sum().toDouble() / steps)
                causes.entries.sortedByDescending { it.value }.take(25).forEach { results += "CAUSE %s %.2f %s".format(mode, it.value.toDouble() / steps, it.key) }
                changedStates.entries.sortedByDescending { it.value }.take(30).forEach { results += "CHANGED %s %.2f %s".format(mode, it.value.toDouble() / steps, it.key) }
                byLabel.entries.sortedByDescending { it.value }.take(30).forEach { results += "FOCUSABLE %s %.2f %s".format(mode, it.value.toDouble() / steps, it.key.takeLast(36)) }
                composed.entries.sortedByDescending { it.value }.take(40).forEach { results += "COMPOSED %s %.2f %s".format(mode, it.value.toDouble() / steps, it.key.take(160)) }
            }
        } finally {
            com.snacks.player.tv.PerfSwitches.apply(true, "")
            counting = false
            setPrefetch?.invoke(prefetchObject, null)
            watching?.dispose()
        }
        println((if (grid) "Grid work:\n" else "Row work:\n") + results.joinToString("\n"))
    }
    @Test
    fun aDoubleSelectOnACardOpensItsPageOnceAndOneBackLeavesIt() {
        launch(Start.HOME)
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(16)
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        val opened = screens()
        assertEquals("one page over Home ($opened)", 2, opened.size)
        back()
        loaded()
        assertEquals("one Back is Home again", listOf<com.snacks.player.tv.ui.Screen>(com.snacks.player.tv.ui.Screen.Home), screens())
    }

    @Test
    fun pickingARecentSearchPutsFocusOnItsFirstResultOrTheKeypad() {
        launch(Start.SEARCH) { it.recentSearches().add("the"); it.recentSearches().add("qq") }
        compose.onNode(hasText("the") and hasClickAction()).requestFocus()
        settle(300)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("the results show", compose.onAllNodes(hasText("Movies")).fetchSemanticsNodes().isNotEmpty())
        assertTrue("focus fell into the top bar (${focusedText()})", !focusInBar())
        assertEquals("focus on the first result", "card Dune: Part Two", focusLabel())
        // A recent search with nothing found: the keypad.
        compose.onNode(hasText("\u2715  Clear") and hasClickAction()).requestFocus()
        settle(100)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        compose.onNode(hasText("qq") and hasClickAction()).requestFocus()
        settle(300)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("nothing found", compose.onAllNodes(hasText("No results", substring = true)).fetchSemanticsNodes().isNotEmpty())
        assertEquals("focus on the keypad", "A", focusedText())
    }

    @Test
    fun clearingTheRecentSearchesPutsFocusOnTheKeypad() {
        launch(Start.SEARCH) { it.recentSearches().add("the") }
        compose.onNode(hasText("Clear history") and hasClickAction()).requestFocus()
        settle(300)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("the history is gone", compose.onAllNodes(hasText("Recent searches")).fetchSemanticsNodes().isEmpty())
        assertTrue("focus fell into the top bar (${focusedText()})", !focusInBar())
        assertEquals("focus on the keypad", "A", focusedText())
    }

    @Test
    fun leftFromASettingsRowLandsOnItsOwnSection() {
        launch(Start.SETTINGS)
        compose.onNode(hasText("Playback") and hasClickAction()).requestFocus()
        settle(300)
        assertTrue("Playback first (${focusedText()})", focusedText().contains("Playback"))
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertTrue("on Autoplay (${focusedText()})", focusedText().contains("Autoplay"))
        key(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
        assertTrue("Left lands on Playback (${focusedText()})", focusedText().contains("Playback"))
        assertTrue("the Playback section still shows", compose.onAllNodes(hasText("Autoplay next episode", substring = true), useUnmergedTree = true).fetchSemanticsNodes().isNotEmpty())
    }

    /**
     * Settings › Playback's "Auto-select forced subtitles": no row from a server without the setting (its forced subtitles
     * stay automatic: nothing to switch); from one with it, Select turns it Off and On again, the server sent that member.
     */
    @Test
    fun autoSelectForcedSubtitlesShowsFromAServerWithTheSettingAndSelectTurnsItOff() {
        fun rows() = compose.onAllNodes(hasText("Auto-select forced subtitles", substring = true), useUnmergedTree = true).fetchSemanticsNodes()
        fun toPlayback() {
            compose.onNode(hasText("Playback") and hasClickAction()).requestFocus()
            settle(300)
            key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
            loaded()
        }
        launch(Start.SETTINGS)
        toPlayback()
        assertTrue("no row from a server without the setting", rows().isEmpty())
        leave()

        val library = AwkwardLibrary().apply { preferences = """{"autoForcedSubtitles":true}""" }
        launch(Start.SETTINGS, library)
        toPlayback()
        repeat(10) { if (!focusedText().contains("Auto-select forced")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on the row (${focusedText()})", focusedText().contains("Auto-select forced"))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("the server keeps Off (${library.preferences})", library.preferences.contains("\"autoForcedSubtitles\":false"))
        assertTrue("still on the row (${focusedText()})", focusedText().contains("Auto-select forced"))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("and On again (${library.preferences})", library.preferences.contains("\"autoForcedSubtitles\":true"))
    }

    @Test
    fun backFromAnEpisodesPlayerComesBackToThatEpisode() {
        val library = AwkwardLibrary()
        val (_, fake) = launch(Start.SHOW, library)
        repeat(14) { if (!focusedText().contains("Good News About Hell")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on the episode (${focusedText()})", focusedText().contains("Good News About Hell"))
        assertEquals("no progress yet", 0.0, episodeOnPage(24)?.userState?.positionSeconds ?: 0.0, 0.0)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("the episode plays (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Player)
        back()
        repeat(2) { loaded() }
        assertTrue("focus back on the episode (${focusedText()})", focusedText().contains("Good News About Hell"))
        val row = compose.onAllNodes(isFocused()).fetchSemanticsNodes().last().boundsInRoot
        assertTrue("the episode is on screen ($row)", row.top >= 0f && row.bottom <= compose.onAllNodes(isRoot())[0].fetchSemanticsNode().boundsInRoot.bottom)
        // Its row shows the progress the server now keeps for it.
        assertEquals("the server keeps where it was (${fake.seen.filter { it.path.contains("playback") }.map { it.method + " " + it.path }})", 60.0, library.playedTo[24] ?: 0.0, 0.0)
        assertEquals("its row's progress", 60.0, episodeOnPage(24)?.userState?.positionSeconds ?: 0.0, 0.0)
    }

    /** Episode [id] as the title page on top lists it. */
    private fun episodeOnPage(id: Int): com.snacks.player.tv.api.Item? {
        val store = com.snacks.player.tv.ui.NavigatorProbe.current?.top?.viewModelStore ?: return null
        val page = store.keys().mapNotNull { store[it] as? com.snacks.player.tv.ui.detail.DetailViewModel }.firstOrNull() ?: return null
        return page.state.value.episodes.firstOrNull { it.id == id }
    }

    @Test
    fun aTitleTakenOffMyListOnItsPageLeavesTheMyListGridAtOnce() {
        val library = AwkwardLibrary()
        launch(Start.HOME, library)
        toBar()
        repeat(6) { if (focusedText() != "My List") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("My List", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("Dune is listed", compose.onAllNodes(hasText("Dune: Part Two")).fetchSemanticsNodes().isNotEmpty())
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        val page = screens().last()
        assertTrue("a title's page ($page)", page is com.snacks.player.tv.ui.Screen.Detail)
        val id = (page as com.snacks.player.tv.ui.Screen.Detail).itemId
        val title = mapOf(1 to "Dune: Part Two", 2 to library.longTitle, 20 to "Severance").getValue(id)
        // Along the title's buttons to My List, and Select: off the list.
        repeat(5) { if (focusLabel() != "My List") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on My List", "My List", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("off the list on the server", id !in library.myList)
        back()
        settle(300)
        assertTrue("the grid dropped $title at once", compose.onAllNodes(hasText(title)).fetchSemanticsNodes().isEmpty())
    }

    /** How a playback from a Continue watching card ends, and what the row then holds (the server's answer after it). */
    private enum class PlayerEnd(val before: List<Int>, val card: Int, val after: List<Int>, val expected: Int) {
        // Back mid-title: the title played comes first.
        BACK(listOf(1, 26, 2), 1, listOf(26, 1, 2), 26),
        // A film's end: it leaves the row; the card now in its place.
        END_OF_A_FILM(listOf(1, 26, 2), 0, listOf(26, 2), 26),
        // An episode's end, autoplay off: its show's next episode takes a card at the front.
        END_OF_AN_EPISODE(listOf(1, 26, 2), 1, listOf(24, 1, 2), 24),
        // Up Next dismissed (Back on its card), then the episode's end.
        UP_NEXT_DISMISSED(listOf(1, 26, 2), 1, listOf(24, 1, 2), 24),
        // Autoplay on (Up Next taken, or ignored until its countdown ran out): the next episode plays, then ends.
        UP_NEXT_TAKEN(listOf(1, 25, 2), 1, listOf(24, 1, 2), 24),
        // The last episode's end: the show leaves the row; the card now in its place.
        END_OF_THE_LAST_EPISODE(listOf(1, 26, 2), 1, listOf(1, 2), 2),
    }

    @Test
    fun everyWayAPlaybackEndsBringsFocusBackToItsCardFullyOnScreen() {
        // Each way twice: the server's new row in before Home shows again, and only after Home shows (focus back on the
        // card it played from first, then that card's title leaves the row).
        val results = PlayerEnd.values().flatMap { way -> listOf(false, true).map { late -> playerEnds(way, late) } }
        println("Player ends:\n" + results.joinToString("\n"))
    }

    private fun playerEnds(way: PlayerEnd, late: Boolean): String {
            val library = AwkwardLibrary().apply { continueIds = way.before }
            val (graph, _) = launch(Start.HOME, library)
            // Down from the stage into Continue watching, along to the card, and Select: it plays. Where each card sits when
            // it is current (its slot), on the way.
            fun focusedLeft() = compose.onAllNodes(isFocused()).fetchSemanticsNodes().last().boundsInRoot.left
            repeat(3) { if (!focusLabel().startsWith("card Continue Watching")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            val slots = arrayListOf(focusedLeft())
            repeat(way.card) {
                key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
                slots += focusedLeft()
            }
            assertTrue("$way: on its card (${focusLabel()})", focusLabel().startsWith("card Continue Watching #${way.card} "))
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertTrue("$way: it plays (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Player)
            // The server's row from here on (late: only once Home shows again).
            if (!late) library.continueIds = way.after
            fun player() = playerModel() ?: throw AssertionError("$way: no player (${screens()})")
            when (way) {
                PlayerEnd.BACK -> back()
                PlayerEnd.END_OF_A_FILM, PlayerEnd.END_OF_AN_EPISODE, PlayerEnd.END_OF_THE_LAST_EPISODE -> player().let { compose.runOnUiThread { it.skipCredits() } }
                PlayerEnd.UP_NEXT_DISMISSED -> player().let { compose.runOnUiThread { it.dismissEnd(); it.skipCredits() } }
                PlayerEnd.UP_NEXT_TAKEN -> {
                    player().let { compose.runOnUiThread { it.playNext() } }
                    // The first episode's session ended: Home (under the next player) asks the server again before it shows.
                    compose.runOnUiThread { graph.stateChanges.touch() }
                    loaded()
                    assertTrue("$way: the next episode plays (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Player && screens().size == 2)
                    player().let { compose.runOnUiThread { it.skipCredits() } }
                }
            }
            if (late) {
                // Home shows again first: focus back on the card it played from, in the rows.
                repeat(2) { loaded() }
                assertEquals("$way, late: Home", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
                assertEquals("$way, late: back on its card", "row:continue:${way.card}:${way.before[way.card]}", homeModel()?.focus?.key)
                assertTrue("$way, late: focus in the rows", homeModel()?.railHasFocus == true)
                library.continueIds = way.after
            }
            // The session's end reported (the test's playback never gets far enough to end its session itself): the screens
            // under the player ask the server again, as SessionReporter's onEnded has them do.
            compose.runOnUiThread { graph.stateChanges.touch() }
            repeat(3) { loaded() }
            val name = if (late) "$way, late" else "$way"
            assertEquals("$name: Home", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
            assertTrue("$name: not in the bar (${focusedText()}, ${focusLabel()})", !focusInBar())
            val row = homeModel()?.state?.value?.rows?.firstOrNull { it.kind == "continue" }?.items?.map { it.id }
            assertEquals("$name: the server's row", way.after, row)
            val at = way.after.indexOf(way.expected)
            // Home's current card (its focus memory follows the card with focus; a card's debug label keeps the place it had
            // when it took focus).
            assertEquals("$name: on the card of ${way.expected} (on ${focusLabel()})", "row:continue:$at:${way.expected}", homeModel()?.focus?.key)
            assertTrue("$name: a card has focus (${focusLabel()})", focusLabel().startsWith("card Continue Watching #"))
            val card = compose.onAllNodes(isFocused()).fetchSemanticsNodes().last().boundsInRoot
            val screen = compose.onAllNodes(isRoot())[0].fetchSemanticsNode().boundsInRoot
            assertTrue("$name: the card fully on screen ($card in $screen)", card.left >= 0f && card.right <= screen.right)
            // In its slot: where a card at that place sat when it was current before.
            slots.getOrNull(at)?.let { slot -> assertEquals("$name: in its slot", slot, card.left, 1f) }
            // The stage shows that card's title (never one the row no longer has).
            assertEquals("$name: the stage", way.expected, homeModel()?.hero?.value?.item?.id)
            leave()
            return "$name -> card #$at, fully on screen, in its slot"
    }

    /** The selected season's tab label on the title page on top (null elsewhere). */
    private fun selectedSeasonLabel(): String? {
        val store = com.snacks.player.tv.ui.NavigatorProbe.current?.top?.viewModelStore ?: return null
        val page = store.keys().mapNotNull { store[it] as? com.snacks.player.tv.ui.detail.DetailViewModel }.firstOrNull() ?: return null
        val state = page.state.value
        val season = state.item?.seasons?.firstOrNull { it.id == state.seasonId } ?: return null
        return when (season.index) {
            0 -> "Specials"
            null -> season.title
            else -> "Season ${season.index}"
        }
    }

    @Test
    fun anEpisodesEndStartsTheNextWithAutoplayUnlessItsUpNextWasDismissed() {
        // The test's playback never reaches its end; Skip Credits ends it the same way (PlayerViewModel.ended).
        for (case in listOf("autoplay on", "Up Next dismissed", "autoplay off")) {
            val library = AwkwardLibrary().apply {
                continueIds = listOf(25, 1, 2)
                if (case == "autoplay off") preferences = """{"autoplayNext":false}"""
            }
            launch(Start.HOME, library)
            repeat(3) { if (!focusLabel().startsWith("card Continue Watching")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            val first = screens().last()
            assertTrue("$case: episode 25 plays ($first)", first is com.snacks.player.tv.ui.Screen.Player && first.play.itemId == 25)
            val player = playerModel()!!
            compose.runOnUiThread {
                if (case == "Up Next dismissed") player.dismissEnd()
                player.skipCredits()
            }
            repeat(2) { loaded() }
            val now = screens()
            if (case == "autoplay on") {
                val next = now.last()
                assertTrue("$case: the next episode (26) starts at once ($now)", next is com.snacks.player.tv.ui.Screen.Player && next.play.itemId == 26 && now.size == 2)
            } else {
                assertEquals("$case: the player closes", listOf(com.snacks.player.tv.ui.Screen.Home), now)
            }
            leave()
        }
    }

    @Test
    fun aKeyHeldAsTheScreenChangesGoesNoFurther() {
        val library = AwkwardLibrary().apply { continueIds = listOf(1, 26, 2, 24, 25, 3) }
        val (graph, _) = launch(Start.HOME, library)
        repeat(3) { if (!focusLabel().startsWith("card Continue Watching")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("a film plays (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Player)
        // Right held; the film ends by itself while it is down; its repeats go on and it is let go on Home.
        val down = SystemClock.uptimeMillis()
        send(AndroidKeyEvent(down, down, AndroidKeyEvent.ACTION_DOWN, AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 0))
        settle(50)
        playerModel()!!.let { compose.runOnUiThread { it.skipCredits(); graph.stateChanges.touch() } }
        repeat(2) { loaded() }
        assertEquals("Home", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
        val landed = homeModel()?.focus?.key
        val label = focusLabel()
        for (repeat in 1..8) {
            send(AndroidKeyEvent(down, down + repeat * 50L, AndroidKeyEvent.ACTION_DOWN, AndroidKeyEvent.KEYCODE_DPAD_RIGHT, repeat, 0, 0, 0, if (repeat == 1) AndroidKeyEvent.FLAG_LONG_PRESS else 0))
            settle(50)
        }
        send(AndroidKeyEvent(down, down + 500, AndroidKeyEvent.ACTION_UP, AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 0))
        loaded()
        assertEquals("the held Right moved nothing on Home (${focusLabel()})", landed, homeModel()?.focus?.key)
        assertEquals("focus where it landed", label, focusLabel())
        // A new press after it moves as ever.
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        assertTrue("a new Right moves (${homeModel()?.focus?.key})", homeModel()?.focus?.key != landed)
    }

    /**
     * Back pressed at once after a page opens (in the same frame), then again: the first Back closes that page and focus
     * lands where the page was opened from; the second is Home's own (up to its bar). On every kind of pop: the stage's
     * Details, a grid card, a title's cast, an album.
     */
    @Test
    fun aBackAtOnceAfterOpeningAPageClosesItAndFocusLandsOnItsOpener() {
        fun opensThenBack(name: String, open: () -> Unit) {
            val opener = focusLabel()
            val below = screens()
            open()
            back()
            loaded()
            assertEquals("$name: the page closed", below, screens())
            assertEquals("$name: focus on its opener", opener, focusLabel())
        }
        val (_, fake) = launch(Start.HOME)
        // The stage's Details.
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        repeat(3) { if (focusedText() != "Details") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on the stage's Details", "Details", focusedText())
        opensThenBack("the stage's Details") { tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER) }
        // Then Back again and two Lefts at once: Home's own Back (its bar), and the Lefts from there.
        back()
        settle(50)
        tap(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
        settle(16)
        tap(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
        loaded()
        assertEquals("Home", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
        assertEquals("Home's Back: its bar's Home tab", "Home", focusedText())
        // A grid card (Movies).
        val gridAsks = fake.requests("/api/media/v1/items").size
        repeat(4) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        // (The grid's first page asked for and in before the Downs: the server answers on its own threads, in real time.)
        untilAnswered(fake) { fake.requests("/api/media/v1/items").size > gridAsks }
        repeat(3) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on a grid card (${focusLabel()})", focusLabel().startsWith("card "))
        opensThenBack("a grid card") { tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER) }
        leave()
        // A title's cast (a person page).
        launch(Start.FILM)
        repeat(8) { if (!focusLabel().startsWith("person ") && !focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on the cast (${focusLabel()})", focusLabel().isNotEmpty() && !focusInBar())
        opensThenBack("a person") { tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER) }
        leave()
        // An album (on an artist's page).
        launch(Start.ARTIST)
        repeat(8) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on an album (${focusLabel()})", focusLabel().startsWith("card "))
        opensThenBack("an album") { tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER) }
    }

    /**
     * Back from the page a card far down a grid opened, and Back again at once (before focus is back on the card): the
     * second Back is Home's own (the grid to its top, focus on its tab). Down from there goes to the page's chips and then
     * the grid's first row, on screen, and the page that card opens closes back onto it. Down pressed at once after the
     * two Backs goes the same way.
     */
    @Test
    fun backAgainAtOnceOnAGridLeavesItAtItsTopAndDownLandsOnItsFirstRow() {
        fun focusedOnScreen(what: String) {
            val card = compose.onAllNodes(isFocused()).fetchSemanticsNodes().last().boundsInRoot
            val screen = compose.onAllNodes(isRoot())[0].fetchSemanticsNode().boundsInRoot
            assertTrue("$what: the card on screen ($card)", card.height > 0f && card.top >= screen.top && card.bottom <= screen.bottom)
        }
        /** From the grid's first row: three rows down, open that card's page, then Back twice at once. */
        fun farCardThenBackTwice(firstRow: List<String>) {
            repeat(3) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            val far = focusLabel()
            assertTrue("on a card three rows down ($far)", far.startsWith("card ") && far !in firstRow)
            tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            settle(300)
            assertTrue("its page", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
            back()
            back()
        }
        launch(Start.HOME)
        // Home's Back: its bar's Home tab; along to Movies.
        back()
        loaded()
        assertEquals("Home's Back: its bar's Home tab", "Home", focusedText())
        repeat(4) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        repeat(3) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        val firstRow = homeModel()!!.state.value.library.take(6).map { "card ${com.snacks.player.tv.data.Catalog.cardTitle(it)}" }
        assertTrue("on the grid's first row (${focusLabel()})", focusLabel() in firstRow)
        farCardThenBackTwice(firstRow)
        loaded()
        assertEquals("Home", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
        assertEquals("the second Back: the grid's tab (focus on ${focusLabel()})", "Movies", focusedText())
        // Down: the page's chips, then the grid.
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        loaded()
        assertTrue("Down from the tab: the page's chips (${focusLabel()})", !focusInBar() && !focusLabel().startsWith("card "))
        focusedOnScreen("Down from the tab")
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        loaded()
        val landed = focusLabel()
        assertTrue("Down from the chips: the grid's first row ($landed)", landed in firstRow)
        focusedOnScreen("Down from the chips")
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("its page", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
        back()
        loaded()
        assertEquals("Back: focus on that card", landed, focusLabel())
        assertTrue("Back: not in the bar", !focusInBar())
        // Again, with Down pressed at once after the two Backs: the chips, on screen; Down from them, the grid's first row.
        farCardThenBackTwice(firstRow)
        tap(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        loaded()
        assertEquals("Home", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
        assertTrue("Down at once: the page's chips (${focusLabel()})", !focusInBar() && !focusLabel().startsWith("card "))
        focusedOnScreen("Down at once")
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        loaded()
        assertTrue("Down from the chips: the grid's first row (${focusLabel()})", focusLabel() in firstRow)
        focusedOnScreen("Down from the chips, after Down at once")
    }

    /** Where two Backs ended: the screens, the focused element, whether it is in the bar and on screen, whether a Details button shows (the stage's), whether "Exit Snacks?" asks. */
    private data class Landing(val screens: List<com.snacks.player.tv.ui.Screen>, val label: String, val inBar: Boolean, val onScreen: Boolean, val details: Boolean, val exitAsked: Boolean)

    private fun landing(): Landing {
        val focused = compose.onAllNodes(isFocused()).fetchSemanticsNodes(atLeastOneRootRequired = false).lastOrNull()?.boundsInRoot
        val screen = compose.onAllNodes(isRoot())[0].fetchSemanticsNode().boundsInRoot
        val onScreen = focused != null && focused.width > 0f && focused.height > 0f && focused.top >= screen.top && focused.bottom <= screen.bottom &&
            focused.left >= screen.left && focused.right <= screen.right
        val details = compose.onAllNodes(hasText("Details"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        val exitAsked = compose.onAllNodes(hasTestTag("exit-dialog"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        return Landing(screens(), focusLabel(), focusInBar(), onScreen, details, exitAsked)
    }

    /**
     * [open] (from a fresh launch: to an element that opens a page, then that page open) followed by two Backs, first
     * slowly (each one settled), then again from a fresh launch with the second Back pressed at once after the first: the
     * two end in the same place, with focus on screen. [between]: what the second Back waits for, if anything; [seen]: what
     * of the two landings is compared; [gapMs]: the second press that long after the first.
     */
    private fun twoBacksAtOnceEndAsTwoSlowOnes(name: String, between: () -> Unit = {}, seen: (Landing) -> Landing = { it }, gapMs: Long = 0, open: () -> Unit) {
        open()
        back()
        loaded()
        back()
        loaded()
        val slow = landing()
        leave()
        open()
        back()
        between()
        // (The second press [gapMs] after the first, as the TV's own double Backs: press to press.)
        if (gapMs > keyMs) settle(gapMs - keyMs)
        back()
        loaded()
        val atOnce = landing()
        leave()
        assertTrue("$name: two slow Backs leave focus on screen ($slow)", slow.onScreen)
        assertEquals("$name: two Backs at once end as two slow ones", seen(slow), seen(atOnce))
    }

    /**
     * As the TV's double Backs (part 22, passed there): Back from the page a Movies card on the grid's fourth line opened
     * (the grid scrolled down), the second Back at once, +156, +310 and +603 ms after the first: each as two slow Backs,
     * the grid at its top with focus on the Movies tab.
     */
    @Test
    fun backTwiceOnAGridsFourthLineEndsOnItsTopAtTheTvsGaps() {
        for (gap in longArrayOf(0L, 156L, 310L, 603L)) {
            twoBacksAtOnceEndAsTwoSlowOnes("a Movies card, fourth line, second Back +$gap ms", gapMs = gap) {
                launch(Start.HOME)
                back()
                loaded()
                repeat(4) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                loaded()
                repeat(3) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                repeat(3) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                assertTrue("on a card four lines down (${focusLabel()})", focusLabel().startsWith("card "))
                tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                loaded()
                assertTrue("its page", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
            }
        }
    }

    /**
     * As the TV's double Backs (part 22, passed there): Back from the title page a Home row's card opened, the second Back
     * at once, +156, +310 and +603 ms after: each as two slow Backs, the Home tab, no "Exit Snacks?".
     */
    @Test
    fun backTwiceOnAHomeRowsTitleEndsOnTheHomeTabAtTheTvsGaps() {
        for (gap in longArrayOf(0L, 156L, 310L, 603L)) {
            twoBacksAtOnceEndAsTwoSlowOnes("a Home row's title, second Back +$gap ms", gapMs = gap) {
                launch(Start.HOME, AwkwardLibrary().apply { continueIds = listOf(26, 1, 2) })
                repeat(6) { if (!focusLabel().startsWith("card Shows")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                assertTrue("on the Shows row (${focusLabel()})", focusLabel().startsWith("card Shows"))
                tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                loaded()
                assertTrue("its page", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
            }
        }
    }

    /**
     * A Home row's card moved off the screen while its page was open (rows came above it): Back, and Back again at once or
     * shortly after, while the rail brings the card on: as two slow Backs (the Home tab), never Home's next step
     * ("Exit Snacks?").
     */
    @Test
    fun backTwiceOnACardMovedOffTheScreenEndsAsTwoSlowBacks() {
        for (gap in longArrayOf(0L, 156L, 310L)) {
            twoBacksAtOnceEndAsTwoSlowOnes("a Shows card moved down by rows above it, second Back +$gap ms", gapMs = gap) {
                val library = AwkwardLibrary().apply { continueIds = listOf(26, 1, 2) }
                launch(Start.HOME, library)
                repeat(6) { if (!focusLabel().startsWith("card Shows")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                assertTrue("on the Shows row (${focusLabel()})", focusLabel().startsWith("card Shows"))
                tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                loaded()
                library.rowsAbove = 3
                myListTwice()
            }
        }
    }

    /** Search: Back from the page a result far down the results opened, and Back again at once. */
    @Test
    fun backTwiceAtOnceFromASearchResultsPageEndsAsTwoSlowBacks() {
        twoBacksAtOnceEndAsTwoSlowOnes("a search result") {
            launch(Start.SEARCH)
            loaded()
            for (letter in listOf("M", "A")) {
                val nodes = compose.onAllNodes(hasText(letter) and hasClickAction())
                val left = nodes.fetchSemanticsNodes().withIndex().minByOrNull { it.value.boundsInRoot.left }!!.index
                nodes[left].requestFocus()
                settle(100)
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            }
            loaded()
            // Into the results, then three lines down: far enough that the results scrolled.
            repeat(8) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            assertTrue("on a result (${focusLabel()})", focusLabel().startsWith("card "))
            val first = focusLabel()
            repeat(3) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            assertTrue("on a result three lines down (${focusLabel()})", focusLabel().startsWith("card ") && focusLabel() != first)
            tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            settle(300)
            assertTrue("its page", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
        }
    }

    /**
     * Settings: Back on the profile picker it opened (Cancel, back to its Switch profile row), and Back again: at once,
     * while the picker still waits for the profile to come back, and as Settings is back (in the frame it is composed,
     * before focus is on that row). Both end as two slow Backs.
     */
    @Test
    fun backTwiceAtOnceFromThePickerSettingsOpenedEndsAsTwoSlowBacks() {
        val picker = {
            val (graph, _) = launch(Start.HOME, household = true) { runBlocking { it.auth.activate(1, null) } }
            compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Settings) }
            loaded()
            key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
            repeat(3) { if (!focusedText().contains("Switch profile")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            assertTrue("on Switch profile (${focusedText()})", focusedText().contains("Switch profile"))
            tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            settle(300)
            assertTrue("the picker", graph.auth.state.value.active == null)
        }
        twoBacksAtOnceEndAsTwoSlowOnes("Settings' picker, Back again at once", open = picker)
        val settingsBack = {
            var frames = 0
            while ((screens().lastOrNull() !is com.snacks.player.tv.ui.Screen.Settings || com.snacks.player.tv.ui.ScreenChanges.pending) && frames++ < 200) settle(16)
        }
        twoBacksAtOnceEndAsTwoSlowOnes("Settings' picker, Back again as Settings is back", settingsBack, open = picker)
    }

    /**
     * The picker Settings opened, another profile (no PIN) picked, and Back pressed while it comes in: that Back does
     * nothing (it is not the picker's Cancel); the profile's Home opens as it always does, focus on its rows, not its bar.
     */
    @Test
    fun aBackWhileAnotherProfileComesInDoesNothing() {
        val (graph, _) = launch(Start.HOME, household = true, server = {
            it.users = listOf(FakeSnacks.user(1, "adult", "Adult", pin = false), FakeSnacks.user(3, "teen", "Teen", pin = false), FakeSnacks.user(2, "kid", "Kid", pin = true))
        }) { runBlocking { it.auth.activate(1, null) } }
        compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Settings) }
        loaded()
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        repeat(3) { if (!focusedText().contains("Switch profile")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("the picker", graph.auth.state.value.active == null)
        repeat(4) { if (focusLabel() != "profile Teen") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on Teen", "profile Teen", focusLabel())
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        back()
        loaded()
        assertEquals("Teen in", 3, graph.auth.state.value.active?.id)
        assertEquals("Teen's Home", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
        assertTrue("focus on Teen's rows, not the bar (${focusLabel()})", !focusInBar() && focusedNode() != null)
        assertTrue("no Back held for later", !com.snacks.player.tv.ui.HeldBack.pending)
    }

    /**
     * Switch profile from Home, then Select on the profile that was watching ("Watching now"), and Back while it comes in
     * (+16, +156 and +310 ms after the Select, held 100 ms, as the TV sent it): a Select's pick, not Cancel's, so that Back
     * does nothing; Home opens with focus in its content (the first Continue watching card), as without the Back.
     */
    @Test
    fun aBackWhileTheWatchingProfileSelectedComesInDoesNothing() {
        val wasKeyMs = keyMs
        try {
            for (after in listOf(16L, 156L, 310L)) {
                val (graph, fake) = launch(Start.HOME, household = true) { runBlocking { it.auth.activate(1, null) } }
                compose.runOnUiThread { graph.auth.leaveProfile() }
                loaded()
                assertTrue("+$after: the picker", graph.auth.state.value.active == null)
                assertEquals("+$after: on the profile watching", "profile Adult", focusLabel())
                // The server slow to let it in: the Back comes while it waits.
                val gate = java.util.concurrent.CountDownLatch(1)
                fake.tokenGate = gate
                keyMs = 16
                val down = SystemClock.uptimeMillis()
                tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                settle((after - (SystemClock.uptimeMillis() - down)).coerceAtLeast(0))
                keyMs = 100
                back()
                keyMs = wasKeyMs
                settle(200)
                assertTrue("+$after: still waiting for the server", graph.auth.state.value.active == null)
                gate.countDown()
                fake.tokenGate = null
                repeat(100) { if (graph.auth.state.value.active == null) network() }
                repeat(2) { loaded() }
                assertEquals("+$after: Adult in", 1, graph.auth.state.value.active?.id)
                assertEquals("+$after: Home", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
                assertTrue("+$after: focus in Home's content, not its bar (${focusedText()}, ${focusLabel()})", !focusInBar() && focusedNode() != null)
                assertTrue("+$after: on Continue watching's first card (${focusLabel()})", focusLabel().startsWith("card Continue Watching #0"))
                assertTrue("+$after: no Back held for later", !com.snacks.player.tv.ui.HeldBack.pending)
                leave()
            }
        } finally {
            keyMs = wasKeyMs
        }
    }

    /**
     * The picker Settings opened: Cancel (Back) refused by the server, with Back pressed again at once while it waited:
     * the picker stays, and that Back goes nowhere; the next Cancel brings Settings back with focus on its Switch profile
     * row, as one Back does (no Back left over to act there).
     */
    @Test
    fun aBackHeldWhileThePickersCancelIsRefusedGoesNowhere() {
        val (graph, fake) = launch(Start.HOME, household = true) { runBlocking { it.auth.activate(1, null) } }
        compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Settings) }
        loaded()
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        repeat(3) { if (!focusedText().contains("Switch profile")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("the picker", graph.auth.state.value.active == null)
        fake.tokenAnswers.add(okhttp3.mockwebserver.MockResponse().setResponseCode(500).setBody("""{"error":"server_error","message":"Try again."}"""))
        back()
        back()
        loaded()
        assertTrue("the picker stays", graph.auth.state.value.active == null)
        assertTrue("no Back held for later", !com.snacks.player.tv.ui.HeldBack.pending)
        back()
        loaded()
        assertEquals("back on Settings", listOf(com.snacks.player.tv.ui.Screen.Home, com.snacks.player.tv.ui.Screen.Settings), screens())
        assertTrue("focus on Switch profile (${focusedText()})", focusedText().contains("Switch profile") && !focusInBar())
    }

    /**
     * Frame by frame for [frames] frames (as Back brings a screen back): every frame where focus sits on an element that is
     * not on the screen at all (scrolled away, or cut off by its list), with where it was.
     */
    private fun focusOffScreen(frames: Int = 90): List<String> {
        val off = ArrayList<String>()
        val screen = compose.onAllNodes(isRoot())[0].fetchSemanticsNode().boundsInRoot
        repeat(frames) { n ->
            settle(16)
            val focused = compose.onAllNodes(isFocused() and !hasAnyAncestor(isPopup()), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).lastOrNull()
                ?: return@repeat
            val at = focused.boundsInRoot
            if (at.width <= 0f || at.height <= 0f || at.bottom <= screen.top || at.top >= screen.bottom || at.right <= screen.left || at.left >= screen.right) {
                off += "+${(n + 1) * 16} ms ${focusLabel()} at $at"
            }
        }
        return off
    }

    /** On a title page: its My List button pressed twice (off and on again, or on and off): the screens below follow. */
    private fun myListTwice() {
        repeat(6) { if (focusLabel() != "My List") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on My List", "My List", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
    }

    /** On a title page: its Watched button pressed twice (watched, then not): the screens below follow. */
    private fun watchedTwice() {
        repeat(6) { if (focusLabel() != "Mark watched" && focusLabel() != "Watched") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertTrue("on Watched (${focusLabel()})", focusLabel() == "Mark watched" || focusLabel() == "Watched")
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
    }

    /**
     * A grid's card ([tab]'s second line) opens its page; while the page is open the server's list changes ([change]: titles
     * come ahead of it, moving it three lines down) and the page changes the title (watched, then not: the grid asks again).
     * Back: focus comes back to that card, never sitting on a card off the screen meanwhile, and the card is on screen.
     */
    private fun aGridsCardComesBackOnScreen(library: AwkwardLibrary, tab: String, change: () -> Unit) {
        launch(Start.HOME, library)
        back()
        loaded()
        repeat(6) { if (focusedText() != tab) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on $tab", tab, focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        repeat(3) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        val card = focusLabel()
        assertTrue("$tab: on a card of the second line ($card)", card.startsWith("card "))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("$tab: its page", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
        change()
        watchedTwice()
        back()
        val off = focusOffScreen()
        loaded()
        assertTrue("$tab: focus never on a card off the screen (${off.take(3)})", off.isEmpty())
        assertEquals("$tab: focus back on its card", card, focusLabel())
        assertTrue("$tab: the card on screen", landing().onScreen)
        leave()
    }

    @Test
    fun aMoviesCardComesBackOnScreenWhenTitlesCameAheadOfIt() {
        val library = AwkwardLibrary()
        aGridsCardComesBackOnScreen(library, "Movies") { library.addedFilms = 18 }
    }

    @Test
    fun aTvShowsCardComesBackOnScreenWhenShowsCameAheadOfIt() {
        val library = AwkwardLibrary().apply { moreShows = 30 }
        aGridsCardComesBackOnScreen(library, "TV Shows") { library.addedShows = 18 }
    }

    @Test
    fun aMyListCardComesBackOnScreenWhenTitlesCameAheadOfIt() {
        val library = AwkwardLibrary().apply { myList.clear(); myList.addAll(1030..1070) }
        aGridsCardComesBackOnScreen(library, "My List") { library.myList.addAll(1000..1017) }
    }

    /** Home: a card of the Shows row opens its page; meanwhile rows come above it. Back: focus comes back to it on screen. */
    @Test
    fun aHomeRowsCardComesBackOnScreenWhenRowsCameAboveIt() {
        val library = AwkwardLibrary()
        launch(Start.HOME, library)
        repeat(8) { if (!focusLabel().startsWith("card Shows")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        val card = focusLabel()
        assertTrue("on the Shows row ($card)", card.startsWith("card Shows"))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("its page", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
        library.rowsAbove = 3
        myListTwice()
        back()
        val off = focusOffScreen()
        loaded()
        assertTrue("focus never on a card off the screen (${off.take(3)})", off.isEmpty())
        assertEquals("focus back on its card", card, focusLabel())
        assertTrue("the card on screen", landing().onScreen)
    }

    /**
     * Back from a page's top (focus in its bar) to Home's top, and Back again at once: as two slow Backs ("Exit Snacks?"),
     * from Search, from Settings, and from a tab's top (Movies) to the Home tab; the stage under the dialog as it is then.
     */
    @Test
    fun backTwiceAtOnceFromAPagesTopEndsAsTwoSlowBacks() {
        twoBacksAtOnceEndAsTwoSlowOnes("Search's top") {
            launch(Start.SEARCH)
            loaded()
            toBar()
            assertTrue("in Search's bar", focusInBar())
        }
        twoBacksAtOnceEndAsTwoSlowOnes("Settings' top") {
            launch(Start.HOME)
            compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Settings) }
            loaded()
            toBar()
            assertTrue("in Settings' bar", focusInBar())
        }
        twoBacksAtOnceEndAsTwoSlowOnes("Movies' top") {
            launch(Start.HOME)
            back()
            loaded()
            repeat(4) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertEquals("on Movies' tab", "Movies", focusedText())
        }
    }

    /**
     * Back from the page a grid card opened, and Right at once (before focus is back): the Right waits for focus to come back
     * to that card and acts from it, as a slow Right would (the next card), never from the bar and never lost.
     */
    @Test
    fun aMoveAtOnceAfterBackFromAGridCardsPageActsFromThatCard() {
        launch(Start.HOME)
        back()
        loaded()
        repeat(4) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        repeat(3) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        val opener = focusLabel()
        val at = gridIndex()
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("its page", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
        back()
        tap(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        loaded()
        assertTrue("not in the bar", !focusInBar())
        assertEquals("Right at once: from $opener to the card after it (${focusLabel()})", at + 1, gridIndex())
    }

    /** A clickable element's text and where it is laid out in the root (not cut by its row's edge), for the chip tests. */
    private data class Laid(val text: String, val left: Float, val right: Float)

    private fun laidOut(matcher: androidx.compose.ui.test.SemanticsMatcher): List<Laid> =
        compose.onAllNodes(matcher).fetchSemanticsNodes().map { node ->
            Laid(node.config.getOrNull(SemanticsProperties.Text)?.joinToString { it.text } ?: "", node.positionInRoot.x, node.positionInRoot.x + node.size.width)
        }.sortedBy { it.left }

    /** The focused element among [matcher]'s, as laid out. */
    private fun focusedLaid(matcher: androidx.compose.ui.test.SemanticsMatcher): Laid? =
        compose.onAllNodes(isFocused() and matcher).fetchSemanticsNodes().lastOrNull()?.let { node ->
            Laid(node.config.getOrNull(SemanticsProperties.Text)?.joinToString { it.text } ?: "", node.positionInRoot.x, node.positionInRoot.x + node.size.width)
        }

    /**
     * Movies' filter chips with a very long genre chosen (wider than the room left): moving along them one by one, right to
     * the last chip and back, each chip in turn takes focus and lies whole inside the row's room (the row slides it on; one
     * wider than the whole room shows its start);
     * the other chips keep their size; each chip's menu opens on the screen.
     */
    @Test
    fun aLongChipNeverLeavesTheChipWithFocusOffTheScreen() {
        val library = AwkwardLibrary()
        launch(Start.HOME, library)
        back()
        loaded()
        repeat(4) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        val chips = hasAnyAncestor(hasTestTag("page-chips")) and hasClickAction()
        val before = laidOut(chips)
        // To the Genre chip, and the long genre chosen in its menu.
        compose.onAllNodes(hasText("Genre", substring = true) and hasClickAction()).onFirst().requestFocus()
        settle(300)
        assertTrue("on Genre (${focusLabel()})", focusLabel().startsWith("Genre"))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        repeat(8) { if (!focusLabel().contains("Extraordinarily")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on the long genre (${focusLabel().take(40)})", focusLabel().contains("Extraordinarily"))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        val after = laidOut(chips)
        val genre = after.indexOfFirst { it.text.contains("Extraordinarily") }
        assertTrue("the long genre's chip (${after.map { it.text.take(12) }})", genre >= 0)
        // The other chips as they were (Clear comes with a filter chosen); the A-Z chip gives way (no room for it).
        assertTrue("the A-Z chip gone (${after.map { it.text.take(12) }})", after.none { it.text == "A\u2013Z" })
        before.filter { !it.text.startsWith("Genre") && it.text != "A\u2013Z" }.forEach { chip ->
            val now = after.firstOrNull { it.text == chip.text }
            assertTrue("${chip.text}: still there", now != null)
            assertEquals("${chip.text}: its size kept", chip.right - chip.left, now!!.right - now.left, 0.5f)
        }
        // The row's room: its box less the 48 dp gutter at its end (where the row is cut).
        val box = compose.onAllNodes(hasTestTag("page-chips"), useUnmergedTree = true).fetchSemanticsNodes().first().boundsInRoot
        val room = box.copy(right = box.right - 48 * compose.activity.resources.displayMetrics.density)
        assertTrue("the row wider than its room (${after.last().right - after.first().left} in ${room.width})", after.last().right - after.first().left > room.width)
        fun focusedWhole(where: String, wanted: String) {
            val at = focusedLaid(chips)
            assertTrue("$where: a chip has focus (${focusedText().take(30)})", at != null)
            assertEquals("$where: the chip", wanted, at!!.text)
            if (at.right - at.left > room.width) {
                // Wider than the whole room (the long genre's own chip): its start shows, clear of the row's faded start
                // (the chips before it slid away under the fade: 28 dp, at most a quarter of the room).
                val clear = minOf(28 * compose.activity.resources.displayMetrics.density, room.width / 4f)
                assertTrue("$where: ${at.text.take(30)}'s start clear of the row's faded start (${at.left} at ${room.left} + $clear)", kotlin.math.abs(at.left - (room.left + clear)) <= 1f)
            } else {
                assertTrue("$where: ${at.text.take(30)} whole inside the row's room (${at.left}..${at.right} in ${room.left}..${room.right})", at.left >= room.left - 1f && at.right <= room.right + 1f)
            }
        }
        // Right from Genre to the last chip, one chip at a time; then back to the first.
        for (i in genre + 1 until after.size) {
            key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
            loaded()
            focusedWhole("going right", after[i].text)
        }
        for (i in after.size - 2 downTo 0) {
            key(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
            loaded()
            focusedWhole("going left", after[i].text)
        }
        // The last chip's menu and the long genre's own open on the screen.
        val screen = compose.onAllNodes(isRoot())[0].fetchSemanticsNode().boundsInRoot
        for (wanted in listOf(after.last().text, after[genre].text)) {
            compose.onAllNodes(chips and hasText(wanted)).onFirst().requestFocus()
            loaded()
            if (!wanted.contains("Clear")) {
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                loaded()
                val menu = compose.onAllNodes(hasTestTag("filter-menu"), useUnmergedTree = true).fetchSemanticsNodes().firstOrNull()?.boundsInRoot
                println("NavigationFuzzTest chips: ${wanted.take(20)} menu at $menu, row room $room")
                assertTrue("${wanted.take(20)}: its menu opens", menu != null)
                assertTrue("${wanted.take(20)}: its menu on the screen ($menu in $screen)", menu!!.left >= screen.left && menu.right <= screen.right && menu.top >= screen.top && menu.bottom <= screen.bottom)
                back()
                loaded()
            }
        }
    }

    /**
     * Search's recent searches, eight long ones (wider than the line): moving right along them one by one, each takes focus
     * in turn and lies whole on the screen.
     */
    @Test
    fun longRecentSearchesTakeFocusOneByOneWholeOnTheScreen() {
        launch(Start.SEARCH, prepare = { graph -> (0 until 8).forEach { graph.recentSearches().add("a long search number $it " + "z".repeat(24)) } })
        loaded()
        val recent = hasText("a long search number", substring = true) and hasClickAction()
        val order = laidOut(recent)
        assertEquals("eight recent searches", 8, order.size)
        val screen = compose.onAllNodes(isRoot())[0].fetchSemanticsNode().boundsInRoot
        compose.onAllNodes(recent and hasText(order.first().text)).onFirst().requestFocus()
        settle(300)
        for (i in order.indices) {
            if (i > 0) {
                key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
                loaded()
            }
            val at = focusedLaid(recent)
            println("NavigationFuzzTest recent: ${at?.text?.take(24)} at ${at?.left}..${at?.right}")
            assertEquals("Right: the next recent search", order[i].text, at?.text)
            assertTrue("${order[i].text.take(24)} whole on the screen (${at!!.left}..${at.right} in $screen)", at.left >= screen.left && at.right <= screen.right)
        }
    }

    /**
     * Home's rail: from the stage's Play, Down into Continue watching, Down to the next row and Up again at once (the rail
     * still on its way down): once still, focus is on a Continue watching card on the screen.
     */
    @Test
    fun aQuickDownDownUpOnHomesRailLeavesTheCardWithFocusOnTheScreen() {
        launch(Start.HOME, AwkwardLibrary().apply { continueIds = listOf(27, 1, 25, 26, 1) })
        toBar()
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertTrue("on the stage's Play (${focusLabel()})", !focusInBar() && !focusLabel().startsWith("card "))
        tap(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        settle(16)
        tap(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        tap(AndroidKeyEvent.KEYCODE_DPAD_UP)
        settle(1500)
        loaded()
        assertTrue("on a Continue watching card (${focusLabel()})", focusLabel().startsWith("card Continue Watching"))
        assertTrue("the card on the screen (${focusLabel()})", !offScreenFocus())
    }

    /**
     * Search: a letter typed that will find nothing, then at once (before it is searched) Back to the top and Down into the
     * results still shown: when the empty answer replaces them, focus goes to the keypad (as for a picked search that
     * finds nothing), never to the top bar.
     */
    @Test
    fun resultsReplacedUnderFocusSendItToTheKeypadNotTheBar() {
        launch(Start.SEARCH)
        loaded()
        fun typeKey(letter: String) {
            val nodes = compose.onAllNodes(hasText(letter) and hasClickAction())
            val left = nodes.fetchSemanticsNodes().withIndex().minByOrNull { it.value.boundsInRoot.left }!!.index
            nodes[left].requestFocus()
            settle(100)
            tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        }
        "ABCDEF".forEach { typeKey(it.toString()) }
        loaded()
        assertTrue("results for six letters", compose.onAllNodes(hasText("Film 1000", substring = true)).fetchSemanticsNodes().isNotEmpty())
        // The seventh letter (seven find nothing), then Back and Down into the results before it is searched.
        typeKey("G")
        back()
        tap(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        tap(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertTrue("in the results still shown (${focusLabel()})", focusLabel().startsWith("card "))
        loaded()
        assertTrue("nothing found", compose.onAllNodes(hasText("No results", substring = true)).fetchSemanticsNodes().isNotEmpty())
        assertTrue("focus not in the bar (${focusLabel()})", !focusInBar())
        assertTrue("focus on the keypad (${focusLabel()})", focusLabel().startsWith("key "))
    }

    /**
     * Browsing Movies' grid (opened from the bar, nothing to come back to): Down into the grid and Right at once, a frame
     * later: focus stays on the card Right went to, never pulled back to the one Down landed on.
     */
    @Test
    fun aMoveAtOnceAfterEnteringAGridIsNeverPulledBack() {
        launch(Start.HOME)
        back()
        loaded()
        repeat(4) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        // Down to the chips, then Down into the grid and Right a frame later.
        repeat(2) { if (!focusLabel().startsWith("card ") && focusInBar()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        tap(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        val landed = focusLabel()
        settle(16)
        tap(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        loaded()
        val library = homeModel()!!.state.value.library.map { "card " + com.snacks.player.tv.data.Catalog.cardTitle(it) }
        assertTrue("Down went into the grid ($landed)", landed in library)
        assertEquals("Right a frame later kept: the card beside it", library[library.indexOf(landed) + 1], focusLabel())
    }

    /**
     * Browsing Movies' grid with pages of it appended as it scrolls: Down, one line a press, held and tapped; after every
     * press, the card with focus is whole on the screen.
     */
    @Test
    fun browsingAGridWhilePagesAreAppendedKeepsTheCardWithFocusOnTheScreen() {
        launch(Start.HOME)
        back()
        loaded()
        repeat(4) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        repeat(3) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("in the grid (${focusLabel()})", focusLabel().startsWith("card "))
        val screen = compose.onAllNodes(isRoot())[0].fetchSemanticsNode().boundsInRoot
        fun whole(where: String) {
            val at = compose.onAllNodes(isFocused()).fetchSemanticsNodes().last().let { androidx.compose.ui.geometry.Rect(it.positionInRoot, androidx.compose.ui.geometry.Size(it.size.width.toFloat(), it.size.height.toFloat())) }
            val shown = compose.onAllNodes(isFocused()).fetchSemanticsNodes().last().boundsInRoot
            assertTrue("$where: ${focusLabel()} whole on the screen (laid at $at, shown $shown)", shown.height >= at.height - 1f && at.top >= screen.top && at.bottom <= screen.bottom)
        }
        val start = homeModel()!!.state.value.library.size
        repeat(12) { n ->
            if (n % 3 == 2) hold(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 3) else tap(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            settle(400)
            network()
            settle(100)
            whole("after press ${n + 1}")
        }
        assertTrue("pages appended meanwhile (${homeModel()!!.state.value.library.size} after $start)", homeModel()!!.state.value.library.size > start)
    }

    /**
     * The player closed (by Back, and by the film ending) leaves no video player behind: none made after it closed, every
     * one it made released.
     */
    @Test
    fun aClosedPlayerLeavesNoPlayerBehind() {
        for (way in listOf("Back", "the film's end")) {
            val before = com.snacks.player.tv.ui.player.PlayersAlive.count.get()
            launch(Start.FILM, AwkwardLibrary().apply { continueIds = listOf(26, 1, 2) })
            assertTrue("on Play (${focusLabel()})", focusLabel() == "Play" || focusLabel() == "Resume")
            tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertTrue("$way: the player", screens().last() is com.snacks.player.tv.ui.Screen.Player)
            assertEquals("$way: one player while it plays", before + 1, com.snacks.player.tv.ui.player.PlayersAlive.count.get())
            if (way == "Back") back() else playerModel()!!.let { player -> compose.runOnUiThread { player.skipCredits() } }
            loaded()
            assertTrue("$way: the title page again (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
            settle(1000)
            assertEquals("$way: no player left once it closed", before, com.snacks.player.tv.ui.player.PlayersAlive.count.get())
            leave()
        }
    }

    /** The episode the player on top plays, if one is on top. */
    private fun playingItem(): Int? = (screens().lastOrNull() as? com.snacks.player.tv.ui.Screen.Player)?.play?.itemId

    /**
     * An autoplay chain from episode 24 (Continue watching's first card): [hops] hops to the next episode, each by [hop] on
     * the player's model, then the player closed by [close]. At most one live player at any frame of it; none after the
     * close; every playback session the server made was ended; one session an episode (none made after its screen closed).
     * Each hop waits up to [frames] frames for the next episode; what each episode's player showed before it is returned.
     */
    private fun chain(
        name: String,
        hops: Int,
        hop: (com.snacks.player.tv.ui.player.PlayerViewModel) -> Unit,
        close: () -> Unit,
        frames: Int = 90,
        // (Select pressed once while the Up Next card's countdown runs: the card's Play now, by the key.)
        selectOnCard: Boolean = false,
        // (The countdown's second Select is pressed at, or below.)
        selectAt: Int = 8,
        // (By default its streams refused: each session stays on the server until the app ends it.)
        setup: AwkwardLibrary.() -> Unit = { streamsRefused = true },
    ): List<HopSeen> {
        val library = AwkwardLibrary().apply { continueIds = listOf(24, 1, 2); chainOn = true; busyEveryThird = false; setup() }
        val seen = ArrayList<HopSeen>()
        val base = com.snacks.player.tv.ui.player.PlayersAlive.count.get()
        fun alive() = com.snacks.player.tv.ui.player.PlayersAlive.count.get() - base
        val (_, server) = launch(Start.HOME, library)
        repeat(3) { if (!focusLabel().startsWith("card Continue Watching")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        val order = listOf(24, 25, 26, 28, 29)
        assertEquals("$name: episode 24 plays", 24, playingItem())
        // (Each episode's session made first: the server may answer busy at first, and the player asks again.)
        fun madeIt() = repeat(80) { if (playerModel()?.state?.value?.method.isNullOrEmpty()) { network(); settle(100) } }
        var most = alive()
        repeat(hops) { n ->
            madeIt()
            val player = playerModel()
            assertTrue("$name: hop ${n + 1}: a player with its session (${player?.state?.value?.let { it.method + " next " + it.next?.id + " error " + it.error }})", player != null && player.state.value.next != null || n + 1 == 5)
            compose.runOnUiThread { hop(player!!) }
            val countdowns = ArrayList<Int>()
            var position = -1L
            var pressed = false
            repeat(frames) { frame ->
                if (frame >= 90 && playingItem() == order[n + 1]) return@repeat
                settle(16)
                most = maxOf(most, alive())
                if (frame % 6 == 0) network()
                if (playingItem() == order[n]) playerModel()?.let { model ->
                    model.state.value.countdown?.let { if (countdowns.lastOrNull() != it) countdowns += it }
                    position = model.player.currentPosition
                }
                if (selectOnCard && !pressed && (countdowns.lastOrNull() ?: 99) <= selectAt) {
                    pressed = true
                    assertTrue("$name: hop ${n + 1}: on the card's Play now (${focusedText()})", focusedText().contains("Play now"))
                    key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                }
            }
            seen += HopSeen(countdowns, position)
            loaded()
            most = maxOf(most, alive())
            assertEquals("$name: hop ${n + 1}: the next episode plays", order[n + 1], playingItem())
            assertEquals("$name: hop ${n + 1}: one player on the stack (${screens()})", 1, screens().count { it is com.snacks.player.tv.ui.Screen.Player })
            assertEquals("$name: hop ${n + 1}: one live player", 1, alive())
        }
        madeIt()
        close()
        repeat(2) { loaded() }
        quiet(server)
        settle(500)
        assertTrue("$name: at most one live player at any time (most $most)", most <= 1)
        assertEquals("$name: no player left after the close", 0, alive())
        assertTrue("$name: no player on the stack (${screens()})", screens().none { it is com.snacks.player.tv.ui.Screen.Player })
        val made = library.sessionsMade
        assertEquals("$name: every session the server made was ended (made $made; asked: ${server.seen.filter { it.path.contains("playback") }.map { it.method + " " + it.path.substringBefore("?").substringAfterLast("v1/") }})", made.keys, library.sessionsEnded.toSet())
        val perEpisode = made.values.groupingBy { it }.eachCount()
        assertEquals("$name: one session an episode, none after its screen closed", order.take(hops + 1).associateWith { 1 }, perEpisode)
        leave()
        return seen
    }

    /** An episode's player before its hop: the Up Next countdown's seconds it showed, in turn, and its last playback position. */
    private class HopSeen(val countdowns: List<Int>, val positionMs: Long)

    /**
     * What a playback's subtitles did: the cue texts seen in turn, the playback position each was first seen at, the text
     * tracks the player itself had selected at any time (none: the app draws the subtitles), and the last position.
     */
    private class SubtitlesSeen(val cues: List<String>, val at: Map<String, Long>, val playerText: Set<String>, val position: Long)

    /** Plays Dune from [library] ([start]) for [seconds] ([during] each 100 ms tick): what its subtitles did. */
    private fun watchSubtitles(
        library: AwkwardLibrary,
        seconds: Int,
        start: Start = Start.PLAY_FILM,
        during: (Int, com.snacks.player.tv.ui.player.PlayerViewModel) -> Unit = { _, _ -> },
    ): SubtitlesSeen {
        launch(start, library)
        val seen = ArrayList<String>()
        val at = LinkedHashMap<String, Long>()
        val playerText = LinkedHashSet<String>()
        var position = 0L
        repeat(seconds * 10) { tick ->
            settle(100)
            if (tick % 3 == 0) network()
            playerModel()?.let { model ->
                during(tick, model)
                model.state.value.cues.map { shown -> (shown as? com.snacks.player.tv.playback.ShownCue.Words)?.text?.toString() ?: "PICTURE" }.forEach { cue ->
                    if (seen.lastOrNull() != cue) seen += cue
                    at.getOrPut(cue) { model.player.currentPosition }
                }
                model.player.currentTracks.groups.filter { it.type == androidx.media3.common.C.TRACK_TYPE_TEXT && it.isSelected }
                    .forEach { group -> playerText += group.getTrackFormat(0).id.toString() }
                position = model.player.currentPosition
            }
        }
        println("Subtitles: cues $seen at $at, the player's own text tracks $playerText, sidecar asked ${library.sidecarAsked.size} ${library.sidecarPaths}, notice ${playerModel()?.state?.value?.notice}, at $position ms")
        return SubtitlesSeen(seen, at, playerText, position)
    }

    private fun media(name: String) = NavigationFuzzTest::class.java.getResourceAsStream("/media/$name")!!.readBytes()

    /** What the subtitle menu has chosen now (null: Off). */
    private fun chosenSubtitle() = playerModel()?.state?.value?.subtitles?.firstOrNull { it.selected }?.id

    /**
     * Direct Play of a file with subtitle tracks of its own (an embedded PGS, then an embedded SRT, both marked default),
     * the session's English text track chosen (a WebVTT): the app fetches it with the access token and draws its cues at
     * their times; the player has no text track at all, so the file's own never show. Off then English again in mid-play
     * (at 8 s) reloads nothing: the same stream, player and session play on, and the WebVTT's cues come back.
     */
    @Test
    fun aChosenTextSubtitleIsDrawnByTheAppNeverByThePlayer() {
        val library = AwkwardLibrary().apply {
            directFile = media("pgs-srt.mkv")
            busyEveryThird = false
            sidecarVtt = "WEBVTT\n\n00:00:00.500 --> 00:00:02.500\nSIDECAR ONE\n\n00:00:05.500 --> 00:00:07.500\nSIDECAR TWO\n\n00:00:08.600 --> 00:00:09.800\nSIDECAR THREE\n"
        }
        var item: androidx.media3.common.MediaItem? = null
        val seen = watchSubtitles(library, 10) { tick, model ->
            if (tick == 79) item = model.player.currentMediaItem
            if (tick == 80) {
                model.selectSubtitle(null)
                model.selectSubtitle("srt1")
            }
            if (tick > 80) assertTrue("tick $tick: the same stream, never loaded again", model.player.currentMediaItem === item)
        }
        assertTrue("the WebVTT's cues show (${seen.cues})", "SIDECAR ONE" in seen.cues && "SIDECAR TWO" in seen.cues)
        assertTrue("and again after Off and English (${seen.cues})", "SIDECAR THREE" in seen.cues)
        assertTrue("never the file's own (${seen.cues})", seen.cues.none { it.startsWith("EMBEDDED") })
        assertTrue("the player itself never had a text track (${seen.playerText})", seen.playerText.isEmpty())
        assertTrue("SIDECAR ONE at its time (${seen.at})", seen.at.getValue("SIDECAR ONE") in 500L..2600L)
        assertTrue("SIDECAR TWO at its time (${seen.at})", seen.at.getValue("SIDECAR TWO") in 5500L..7600L)
        assertTrue("SIDECAR THREE at its time (${seen.at})", seen.at.getValue("SIDECAR THREE") in 8600L..9800L)
        assertTrue("the WebVTT asked for with the access token (${library.sidecarAsked})", library.sidecarAsked.isNotEmpty() && library.sidecarAsked.all { it.startsWith("Bearer ") })
        assertEquals("one session", 1, library.sessionsMade.size)
    }

    /**
     * The file starting at 1.4 s (its first sample's time): the server shifts the WebVTT's cues by that start (its rule
     * for sidecars and for the file's own text tracks), and they show at those times on Direct Play's timeline.
     */
    @Test
    fun aChosenTextSubtitleLinesUpWithAFileThatStartsLate() {
        val library = AwkwardLibrary().apply {
            directFile = media("pgs-srt-start1400.mkv")
            busyEveryThird = false
            sidecarVtt = "WEBVTT\n\n00:00:01.900 --> 00:00:03.900\nSIDECAR ONE\n\n00:00:06.900 --> 00:00:08.900\nSIDECAR TWO\n"
        }
        val seen = watchSubtitles(library, 10)
        assertTrue("the WebVTT's cues show (${seen.cues})", "SIDECAR ONE" in seen.cues && "SIDECAR TWO" in seen.cues)
        assertTrue("SIDECAR ONE at 1.4 s plus its time (${seen.at})", seen.at.getValue("SIDECAR ONE") in 1900L..3950L)
        assertTrue("SIDECAR TWO at 1.4 s plus its time (${seen.at})", seen.at.getValue("SIDECAR TWO") in 6900L..8950L)
        assertTrue("the player itself never had a text track (${seen.playerText})", seen.playerText.isEmpty())
    }

    /**
     * The WebVTT answered after 120 s (a first conversion of a large file: the server reads the whole file first): the
     * video starts in its usual time and plays on meanwhile, nothing shows, and the cues show once the file arrives.
     */
    @Test
    fun aWebVttAnsweredAfterTwoMinutesNeverHoldsTheVideo() {
        val gate = java.util.concurrent.CountDownLatch(1)
        val library = AwkwardLibrary().apply {
            directFile = media("srt-180s.mkv")
            directSeconds = 180.0
            busyEveryThird = false
            sidecarGate = gate
            sidecarVtt = "WEBVTT\n\n00:00:05.000 --> 00:00:07.000\nEARLY CUE\n\n00:02:05.000 --> 00:02:07.000\nLATE CUE\n"
        }
        var startedAt = -1L
        var waiting = 0
        val seen = try {
            watchSubtitles(library, 135) { tick, model ->
                if (startedAt < 0 && !model.state.value.starting) startedAt = tick * 100L
                if (tick == 600) waiting = com.snacks.player.tv.ui.player.SubtitleFetches.running.get()
                // At 120 s the server answers.
                if (tick == 1200) gate.countDown()
            }
        } finally {
            gate.countDown()
        }
        assertTrue("the video started in its usual time ($startedAt ms)", startedAt in 0L..3000L)
        assertEquals("the WebVTT was still being fetched at 60 s", 1, waiting)
        assertTrue("it played on meanwhile (at ${seen.position} ms)", seen.position >= 130_000L)
        assertTrue("nothing showed before the file arrived (${seen.cues})", "EARLY CUE" !in seen.cues)
        assertTrue("its cues show once it arrives (${seen.cues})", "LATE CUE" in seen.cues)
        assertTrue("LATE CUE at its time (${seen.at})", seen.at.getValue("LATE CUE") in 125_000L..127_100L)
        assertEquals("no notice", null, playerModel()?.state?.value?.notice)
    }

    /**
     * The remote's scrub in the player (playback/Scrub.kt), on a 3-minute film: with the controls hidden, Right held jumps
     * 10 s at once, then moves the timeline's preview while the playhead stays, and plays from the preview on the release
     * (not a rest later); held again that way once the controls have gone, it starts at the first step (nothing of the
     * first hold times it); Left held at the start keeps the preview there however long it is held, playing from it only
     * on the release; Fast-forward held previews from its own 30 s; Back drops a preview, the playhead staying.
     */
    @Test
    fun aHeldKeyScrubsThePreviewAndPlaysFromItOnTheRelease() {
        val library = AwkwardLibrary().apply { directFile = media("srt-180s.mkv"); directSeconds = 180.0; busyEveryThird = false }
        launch(Start.PLAY_FILM, library)
        repeat(100) { if (playerModel()?.state?.value?.starting != false) { settle(100); network() } }
        val model = playerModel()!!
        assertTrue("playing", !model.state.value.starting)
        fun at() = model.player.currentPosition
        fun near(what: String, want: Long, slack: Long = 3_000) = at().let { assertTrue("$what: at $it ms, not about $want", kotlin.math.abs(it - want) <= slack) }
        // The controls go 5 s after the last key.
        fun controlsGone() = repeat(80) { settle(100) }
        /** [code] held: its key-down, [repeats] repeats 50 ms apart ([during] after them), the release. */
        fun held(code: Int, repeats: Int, during: () -> Unit = {}) {
            val down = SystemClock.uptimeMillis()
            for (r in 0..repeats) {
                send(AndroidKeyEvent(down, down + r * 50L, AndroidKeyEvent.ACTION_DOWN, code, r, 0, 0, 0, if (r == 1) AndroidKeyEvent.FLAG_LONG_PRESS else 0))
                settle(50)
            }
            during()
            send(AndroidKeyEvent(down, down + (repeats + 1) * 50L, AndroidKeyEvent.ACTION_UP, code, 0))
            settle(100)
        }
        val right = AndroidKeyEvent.KEYCODE_DPAD_RIGHT

        controlsGone()
        var from = at()
        held(right, 6) { near("the key-down jumped 10 s; the repeats only move the preview", from + 10_000) }
        near("played from the preview (six 10 s steps) on the release", from + 70_000)

        controlsGone()
        from = at()
        held(right, 2)
        near("a second hold starts at the first step", from + 30_000)

        controlsGone()
        from = at()
        held(AndroidKeyEvent.KEYCODE_DPAD_LEFT, 40) { near("pinned at the start past the rest, still not played from", from - 10_000) }
        near("played from the start on the release", 0)

        controlsGone()
        from = at()
        held(AndroidKeyEvent.KEYCODE_MEDIA_FAST_FORWARD, 1) { near("Fast-forward's key-down jumped 30 s", from + 30_000) }
        near("its repeat previewed its own 30 s, played from on the release", from + 60_000)

        from = at()
        tap(right)
        settle(100)
        back()
        repeat(15) { settle(100) }
        near("Back dropped the preview", from + 1_600, slack = 1_500)
        assertTrue("the player stays (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Player)
    }

    /**
     * Subtitles changed in mid-play, text to text and to Off and back: no rebuffer, no new player or session, no new
     * stream; only what is drawn over the video changes.
     */
    @Test
    fun aSubtitleChangeInMidPlayReloadsNothing() {
        val library = AwkwardLibrary().apply {
            directFile = media("srt-40s.mkv")
            directSeconds = 40.0
            busyEveryThird = false
            secondTextTrack = true
            sidecarVtt = "WEBVTT\n\n00:00:00.500 --> 00:00:30.000\nFIRST TRACK\n"
        }
        var players = -1
        var item: androidx.media3.common.MediaItem? = null
        val states = LinkedHashSet<Int>()
        val seen = watchSubtitles(library, 12) { tick, model ->
            if (tick == 29) { item = model.player.currentMediaItem; players = com.snacks.player.tv.ui.player.PlayersAlive.count.get() }
            when (tick) {
                30 -> model.selectSubtitle("srt2")
                60 -> model.selectSubtitle(null)
                80 -> model.selectSubtitle("srt1")
            }
            if (tick >= 30) {
                states += model.player.playbackState
                assertTrue("tick $tick: the same stream", model.player.currentMediaItem === item)
                assertEquals("tick $tick: one player", players, com.snacks.player.tv.ui.player.PlayersAlive.count.get())
            }
            if (tick in 65..79) assertTrue("tick $tick: Off shows nothing (${model.state.value.cues})", model.state.value.cues.isEmpty())
        }
        assertEquals("never rebuffered (${states.joinToString()})", setOf(androidx.media3.common.Player.STATE_READY), states)
        assertEquals("FIRST TRACK, then SECOND TRACK, then FIRST TRACK again (${seen.cues})", listOf("FIRST TRACK", "SECOND TRACK", "FIRST TRACK"), seen.cues)
        assertEquals("one session, no PATCH", 1 to 0, library.sessionsMade.size to library.patches.size)
    }

    /** Back while the WebVTT is still being fetched (a long first conversion): the fetch is cancelled with the player. */
    @Test
    fun backWhileTheWebVttIsFetchedCancelsTheFetch() {
        val gate = java.util.concurrent.CountDownLatch(1)
        val library = AwkwardLibrary().apply {
            directFile = media("srt-40s.mkv")
            directSeconds = 40.0
            busyEveryThird = false
            sidecarGate = gate
        }
        val before = com.snacks.player.tv.ui.player.SubtitleFetches.running.get()
        try {
            watchSubtitles(library, 3)
            assertEquals("the WebVTT is being fetched", before + 1, com.snacks.player.tv.ui.player.SubtitleFetches.running.get())
            back()
            loaded()
            var left = -1
            repeat(30) { if (left != before) { settle(100); network(); left = com.snacks.player.tv.ui.player.SubtitleFetches.running.get() } }
            assertEquals("the fetch ended with the player", before, left)
            assertTrue("the player closed (${screens()})", screens().none { it is com.snacks.player.tv.ui.Screen.Player })
        } finally {
            gate.countDown()
        }
    }

    /** The server still converting the WebVTT (503, Retry-After 1, twice), then answering: the cues show, no notice. */
    @Test
    fun aWebVttStillConvertingIsAskedAgainAndShows() {
        val library = AwkwardLibrary().apply {
            directFile = media("srt-40s.mkv")
            directSeconds = 40.0
            busyEveryThird = false
            sidecarBusy = 2
            sidecarVtt = "WEBVTT\n\n00:00:05.500 --> 00:00:07.500\nSIDECAR TWO\n"
        }
        val seen = watchSubtitles(library, 9)
        assertEquals("asked three times (${library.sidecarPaths})", 3, library.sidecarAsked.size)
        assertTrue("its cues show (${seen.cues})", "SIDECAR TWO" in seen.cues)
        assertEquals("no notice", null, playerModel()?.state?.value?.notice)
        assertEquals("still chosen", "srt1", chosenSubtitle())
    }

    /** The WebVTT's first two connections cut off: asked again 2 s apart, its cues show, no notice. */
    @Test
    fun aWebVttWhoseFirstConnectionsAreCutOffStillShows() {
        val library = AwkwardLibrary().apply {
            directFile = media("srt-40s.mkv")
            directSeconds = 40.0
            busyEveryThird = false
            sidecarDrops = 2
            sidecarVtt = "WEBVTT\n\n00:00:07.000 --> 00:00:09.000\nSIDECAR LATE\n"
        }
        val seen = watchSubtitles(library, 10)
        assertTrue("asked again after the cut-off connections (${library.sidecarAsked.size} asked)", library.sidecarAsked.size > 2)
        assertEquals("no notice", null, playerModel()?.state?.value?.notice)
        assertTrue("its cues show (${seen.cues})", "SIDECAR LATE" in seen.cues)
    }

    /**
     * The server can't convert the track (404): "These subtitles can't be shown.", subtitles Off, the video plays on. Any
     * other failure (500): the subtitle notice, Off, the video plays on.
     */
    @Test
    fun aWebVttTheServerCantGiveSaysSoAndTurnsSubtitlesOff() {
        for ((status, words) in listOf(404 to "These subtitles can't be shown.", 500 to "These subtitles couldn't be loaded.")) {
            val library = AwkwardLibrary().apply {
                directFile = media("srt-40s.mkv")
                directSeconds = 40.0
                busyEveryThird = false
                sidecarStatus = status
            }
            var notice: String? = null
            val seen = watchSubtitles(library, 4) { _, model -> model.state.value.notice?.let { notice = it } }
            val state = playerModel()?.state?.value
            assertEquals("$status: the notice", words, notice)
            assertTrue("$status: no error, it plays on (${state?.error}, at ${seen.position} ms)", state?.error == null && seen.position >= 3000L)
            assertEquals("$status: subtitles Off", null, chosenSubtitle())
            assertEquals("$status: asked once", 1, library.sidecarAsked.size)
            leave()
        }
    }

    /**
     * HLS ("transcode"): the cues, on the playback's time, show at their times on the stream's timeline, and again after a
     * seek (to 30 s); a cue the seek passed doesn't.
     */
    @Test
    fun hlsCuesShowAtTheirTimesAndAfterASeek() {
        val library = AwkwardLibrary().apply {
            hlsSegment = media("hls-dvb.ts")
            busyEveryThird = false
            sidecarVtt = "WEBVTT\n\n00:00:02.000 --> 00:00:04.000\nHLS ONE\n\n00:00:20.000 --> 00:00:22.000\nHLS SKIPPED\n\n00:00:31.000 --> 00:00:33.000\nHLS AFTER SEEK\n"
        }
        val seen = watchSubtitles(library, 10) { tick, model ->
            if (tick == 50) model.seekTo(30_000)
        }
        assertTrue("HLS ONE at its time (${seen.at})", (seen.at["HLS ONE"] ?: -1L) in 2000L..4100L)
        assertTrue("HLS AFTER SEEK at its time (${seen.at})", (seen.at["HLS AFTER SEEK"] ?: -1L) in 31_000L..33_100L)
        assertTrue("never the cue the seek passed (${seen.cues})", "HLS SKIPPED" !in seen.cues)
        assertTrue("the player itself never had a text track (${seen.playerText})", seen.playerText.isEmpty())
    }

    /**
     * A PATCH that makes a new session (another quality) while the first WebVTT is still being fetched: the new session's
     * WebVTT is fetched (its url changed), and the old one's answer, coming after, is dropped.
     */
    @Test
    fun aNewSessionsWebVttIsFetchedAndTheOldAnswerDropped() {
        val gate = java.util.concurrent.CountDownLatch(1)
        val library = AwkwardLibrary().apply {
            directFile = media("srt-40s.mkv")
            directSeconds = 40.0
            busyEveryThird = false
            sidecarGate = gate
            sidecarGateFirst = true
            sidecarVtt = "WEBVTT\n\n00:00:04.000 --> 00:00:30.000\nTHE CUE\n"
        }
        val seen = try {
            watchSubtitles(library, 8) { tick, model ->
                if (tick == 20) model.chooseQuality(com.snacks.player.tv.playback.QualityAction.Patch("720"))
                if (tick == 50) gate.countDown()
            }
        } finally {
            gate.countDown()
        }
        assertEquals("both sessions' WebVTTs asked for (${library.sidecarPaths})", 2, library.sidecarPaths.distinct().size)
        assertTrue("the new one's cues show (${seen.cues})", "THE CUE" in seen.cues)
        assertEquals("no notice", null, playerModel()?.state?.value?.notice)
    }

    /**
     * Direct Play of pgs-srt.mkv, its own tracks named as the server names them (e0 its PGS, e1 its SRT, chosen): the
     * SRT shows from the file at its times, then the PGS once chosen (a picture cue), then nothing once Off. No subtitle
     * is asked of the server, nothing is PATCHed, and the stream is never loaded again. The PGS lists without "Burned in".
     */
    @Test
    fun directPlayShowsTheFilesOwnSubtitlesTextAndPgs() {
        val library = AwkwardLibrary().apply {
            directFile = media("pgs-srt.mkv")
            busyEveryThird = false
            embeddedTracks = true
        }
        var item: androidx.media3.common.MediaItem? = null
        val pictureAt = ArrayList<Long>()
        var pgsHint: String? = "unread"
        val seen = watchSubtitles(library, 10) { tick, model ->
            if (item == null) item = model.player.currentMediaItem
            if (item != null) assertTrue("tick $tick: the same stream", model.player.currentMediaItem === item)
            when (tick) {
                40 -> {
                    pgsHint = model.state.value.subtitles.firstOrNull { it.id == "e0" }?.hint
                    model.selectSubtitle("e0")
                }
                80 -> model.selectSubtitle(null)
            }
            if (model.state.value.cues.any { it is com.snacks.player.tv.playback.ShownCue.Picture }) pictureAt += model.player.currentPosition
            if (tick >= 85) assertTrue("tick $tick: Off shows nothing (${model.state.value.cues})", model.state.value.cues.isEmpty())
        }
        assertTrue("the SRT from the file at its time (${seen.at})", (seen.at["EMBEDDED ONE"] ?: -1L) in 0L..2100L)
        assertTrue("then the PGS: a picture at 5–7 s (${pictureAt.firstOrNull()}..${pictureAt.lastOrNull()})", pictureAt.isNotEmpty() && pictureAt.first() in 5000L..7100L)
        assertTrue("the SRT stops once the PGS shows: no words after the first picture (${seen.cues})", seen.cues.drop(seen.cues.indexOf("PICTURE").coerceAtLeast(0)).all { it == "PICTURE" } && "EMBEDDED END" !in seen.cues)
        assertTrue("the player itself read the file's tracks (${seen.playerText})", seen.playerText.size == 2)
        assertEquals("nothing asked of the server for subtitles", emptyList<String>(), library.sidecarPaths.toList())
        assertEquals("nothing PATCHed, one session", 0 to 1, library.patches.size to library.sessionsMade.size)
        assertEquals("the PGS in Direct Play is no burned-in track", null, pgsHint)
    }

    /**
     * A switch between Direct Play and a repackaged stream carries the viewer's subtitle (pgs-srt.mkv, its own PGS e0 and
     * SRT e1; a lower quality leaves Direct Play, Auto comes back): the file's PGS shown from the file is asked burned in
     * by the quality's own PATCH (the menu: English (PGS), Burned in; the file's picture gone at the switch, never left up
     * over the new stream), and Auto drops the burn-in and draws the file's PGS from the file again. The file's SRT goes
     * on through the same track's WebVTT, and back to the file's own. A burn-in refused (422): the quality changes without
     * it, the notice says so, the subtitles are Off and nothing of the file's picture stays.
     */
    @Test
    fun aSwitchBetweenDirectPlayAndARepackagedStreamCarriesTheSubtitle() {
        fun library(refused: Boolean = false) = AwkwardLibrary().apply {
            directFile = media("pgs-srt.mkv")
            hlsSegment = media("hls-dvb.ts")
            busyEveryThird = false
            embeddedTracks = true
            patchLeavesDirect = true
            burnRefused = refused
        }
        fun picturesNow(model: com.snacks.player.tv.ui.player.PlayerViewModel) = model.state.value.cues.count { it is com.snacks.player.tv.playback.ShownCue.Picture }
        fun fileTextOn(model: com.snacks.player.tv.ui.player.PlayerViewModel) = model.player.currentTracks.groups.any { it.type == androidx.media3.common.C.TRACK_TYPE_TEXT && it.isSelected }
        fun menu(model: com.snacks.player.tv.ui.player.PlayerViewModel) = model.state.value.subtitles.firstOrNull { it.selected }?.let { "${it.id ?: "Off"} ${it.hint ?: ""}".trim() } ?: "Off"

        // The PGS: chosen at 2 s, the quality lowered as its picture is up (5–7 s), Auto 2.5 s later.
        val pgs = library()
        val pgsSeen = ArrayList<String>()
        var picturesAfterLeaving = 0
        var leftAt = -1
        watchSubtitles(pgs, 15) { tick, model ->
            if (tick == 20) model.selectSubtitle("e0")
            if (leftAt < 0 && tick > 20 && picturesNow(model) > 0) {
                leftAt = tick
                model.chooseQuality(com.snacks.player.tv.playback.QualityAction.Patch("720"))
            }
            if (leftAt > 0 && tick == leftAt + 25) model.chooseQuality(com.snacks.player.tv.playback.QualityAction.Patch("auto"))
            if (leftAt > 0 && tick in leftAt + 1 until leftAt + 25 && model.state.value.method != "directPlay") picturesAfterLeaving += picturesNow(model)
            if (tick % 10 == 5) pgsSeen += "$tick ${model.state.value.method} ${menu(model)} pictures ${picturesNow(model)} file text ${fileTextOn(model)}"
        }
        leave()
        println("Switches with the file's PGS: patches ${pgs.patches}; $pgsSeen")
        assertTrue("the quality lowered while the PGS's picture is up", leftAt > 0)
        assertTrue("the quality's PATCH asks the PGS burned in (${pgs.patches})", pgs.patches.getOrNull(0)?.let { it.contains("\"quality\":\"720\"") && it.contains("\"subtitleId\":\"e0\"") } == true)
        assertTrue("repackaged: the menu shows it burned in ($pgsSeen)", pgsSeen.any { it.contains(" transcode e0 Burned in ") })
        assertEquals("repackaged: none of the file's picture drawn over the stream", 0, picturesAfterLeaving)
        assertTrue("Auto's PATCH drops the burn-in (${pgs.patches})", pgs.patches.getOrNull(1)?.let { it.contains("\"quality\":\"auto\"") && it.contains("\"subtitleId\":\"off\"") } == true)
        assertTrue("back on Direct Play: the file's PGS chosen and the player reads it again ($pgsSeen)", pgsSeen.last().let { it.contains("directPlay e0 ") && !it.contains("Burned") && it.endsWith("file text true") })

        // The SRT: chosen at 1 s (from the file), the quality lowered at 4 s, Auto at 7 s.
        val srt = library()
        val srtSeen = ArrayList<String>()
        watchSubtitles(srt, 11) { tick, model ->
            when (tick) {
                10 -> model.selectSubtitle("e1")
                40 -> model.chooseQuality(com.snacks.player.tv.playback.QualityAction.Patch("720"))
                70 -> model.chooseQuality(com.snacks.player.tv.playback.QualityAction.Patch("auto"))
            }
            if (tick % 10 == 5) srtSeen += "$tick ${model.state.value.method} ${menu(model)} file text ${fileTextOn(model)}"
        }
        leave()
        println("Switches with the file's SRT: patches ${srt.patches}, WebVTT ${srt.sidecarPaths}; $srtSeen")
        assertTrue("the quality's PATCH asks no burn-in (${srt.patches})", srt.patches.none { it.contains("subtitleId") })
        assertTrue("repackaged: the same track, from its WebVTT ($srtSeen, ${srt.sidecarPaths})", srtSeen.any { it.contains(" transcode e1 file text false") } && srt.sidecarPaths.any { it.endsWith("/e1.vtt") })
        assertTrue("back on Direct Play: the file's own track again ($srtSeen)", srtSeen.last().let { it.contains("directPlay e1 file text true") })

        // A burn-in refused (422): the quality lowered at 6 s with the PGS's picture up.
        val refused = library(refused = true)
        val refusedSeen = ArrayList<String>()
        var picturesAfterRefusal = 0
        watchSubtitles(refused, 9) { tick, model ->
            when (tick) {
                20 -> model.selectSubtitle("e0")
                60 -> model.chooseQuality(com.snacks.player.tv.playback.QualityAction.Patch("720"))
            }
            if (tick > 62) picturesAfterRefusal += picturesNow(model)
            if (tick % 10 == 5) refusedSeen += "$tick ${model.state.value.method} ${menu(model)} notice ${model.state.value.notice}"
        }
        leave()
        println("A burn-in refused: patches ${refused.patches}; $refusedSeen")
        assertTrue("the burn-in asked, then the quality alone with the subtitles off (${refused.patches})", refused.patches.size == 2 && refused.patches[1].contains("\"subtitleId\":\"off\"") && refused.patches[1].contains("\"quality\":\"720\""))
        assertTrue("repackaged, Off, the notice ($refusedSeen)", refusedSeen.last().let { it.contains("transcode Off notice ") && !it.endsWith("notice null") })
        assertEquals("nothing of the file's picture after the refusal", 0, picturesAfterRefusal)
    }

    /**
     * A seek into the middle of a cue the file carries (to 6 s, inside "EMBEDDED TWO", 5–7 s): what the player shows
     * after it (a cue that began before the seek's target).
     */
    @Test
    fun aSeekIntoACueTheFileCarries() {
        val library = AwkwardLibrary().apply {
            directFile = media("pgs-srt.mkv")
            busyEveryThird = false
            embeddedTracks = true
        }
        val afterSeek = ArrayList<String>()
        watchSubtitles(library, 7) { tick, model ->
            if (tick == 30) model.seekTo(6_000)
            if (tick in 33..50) model.state.value.cues.filterIsInstance<com.snacks.player.tv.playback.ShownCue.Words>().forEach { afterSeek += "${model.player.currentPosition}:${it.text}" }
        }
        println("Seek into a cue: after the seek to 6 s, shown $afterSeek")
        assertTrue("the cue that began before the seek's target shows after it ($afterSeek)", afterSeek.any { it.endsWith("EMBEDDED TWO") })
    }

    /** The player's text tracks in a file (a player of its own, nothing played), one format each, in the player's order. */
    private fun textFormatsOf(name: String): List<androidx.media3.common.Format> {
        val file = java.io.File.createTempFile("subtitles", ".mkv")
        file.writeBytes(media(name))
        val player = androidx.media3.exoplayer.ExoPlayer.Builder(ApplicationProvider.getApplicationContext()).build()
        try {
            player.trackSelectionParameters = player.trackSelectionParameters.buildUpon()
                .setTrackTypeDisabled(androidx.media3.common.C.TRACK_TYPE_VIDEO, true)
                .setTrackTypeDisabled(androidx.media3.common.C.TRACK_TYPE_AUDIO, true)
                .setTrackTypeDisabled(androidx.media3.common.C.TRACK_TYPE_TEXT, true)
                .build()
            player.setMediaItem(androidx.media3.common.MediaItem.fromUri(android.net.Uri.fromFile(file)))
            player.prepare()
            repeat(200) { if (player.currentTracks.groups.isEmpty()) { settle(20); network() } }
            return player.currentTracks.groups.filter { it.type == androidx.media3.common.C.TRACK_TYPE_TEXT }.map { it.getTrackFormat(0) }
        } finally {
            player.release()
            file.delete()
        }
    }

    /**
     * The server's tracks matched to the player's on real files: by order among the subtitle streams (the server's
     * stream index), checked against language, codec and forced. pgs-srt.mkv (PGS at stream 0, SRT at 1), and a file
     * whose subtitle streams sit among its video and audio (video 0, SRT 1 English, audio 2, ASS 3 French forced). A
     * disagreement anywhere, or a different count, matches nothing (the order can't be trusted).
     */
    @Test
    fun theServersTracksMatchThePlayersByStreamOrder() {
        val match = com.snacks.player.tv.playback.EmbeddedSubtitles::match
        fun track(id: String, language: String?, codec: String, image: Boolean = false, forced: Boolean = false) =
            com.snacks.player.tv.api.SessionSubtitleTrack(id, "", language, forced = forced, imageBased = image, codec = codec)
        val pgsSrt = textFormatsOf("pgs-srt.mkv")
        println("pgs-srt.mkv: ${pgsSrt.map { "${it.id} ${it.sampleMimeType} ${it.codecs} ${it.language} ${it.selectionFlags}" }}")
        val pgs = track("e0", "eng", "hdmv_pgs_subtitle", image = true)
        val srt = track("e1", "eng", "subrip")
        assertEquals(mapOf("e0" to 0, "e1" to 1), match(listOf(pgs, srt), pgsSrt))
        assertEquals("listed in another order: by stream index still", mapOf("e0" to 0, "e1" to 1), match(listOf(srt, pgs), pgsSrt))
        assertEquals("a separate file beside them is not the file's", mapOf("e0" to 0, "e1" to 1), match(listOf(pgs, srt, track("s7f2", "eng", "srt")), pgsSrt))
        val mixed = textFormatsOf("mixed-av-subs.mkv")
        println("mixed-av-subs.mkv: ${mixed.map { "${it.id} ${it.sampleMimeType} ${it.codecs} ${it.language} ${it.selectionFlags}" }}")
        val english = track("e1", "eng", "subrip")
        val french = track("e3", "fre", "ass", forced = true)
        assertEquals("subtitle streams among video and audio", mapOf("e1" to 0, "e3" to 1), match(listOf(english, french), mixed))
        assertEquals("a codec that disagrees", emptyMap<String, Int>(), match(listOf(english, track("e3", "fre", "subrip", forced = true)), mixed))
        assertEquals("a language that disagrees", emptyMap<String, Int>(), match(listOf(english, track("e3", "ger", "ass", forced = true)), mixed))
        assertEquals("a forced flag that disagrees", emptyMap<String, Int>(), match(listOf(english, track("e3", "fre", "ass")), mixed))
        assertEquals("one more track than the player has", emptyMap<String, Int>(), match(listOf(english, french, track("e5", "eng", "subrip")), mixed))
    }

    /**
     * A file whose only English track is PGS, the profile's subtitles "always": the server's rule picks the PGS and makes
     * the session a burn-in transcode. The TV plays the file as it is instead (one PATCH "off" before anything plays) and
     * draws the same PGS from the file: Direct Play, no burned-in stream ever loaded.
     */
    @Test
    fun aDefaultImageSubtitleNeverTurnsDirectPlayIntoABurnIn() {
        val library = AwkwardLibrary().apply {
            directFile = media("pgs-only.mkv")
            busyEveryThird = false
            embeddedTracks = true
            pgsOnly = true
            defaultBurnsImage = true
        }
        val pictureAt = ArrayList<Long>()
        val loaded = LinkedHashSet<String>()
        val seen = watchSubtitles(library, 8) { _, model ->
            model.player.currentMediaItem?.localConfiguration?.uri?.toString()?.let { loaded += it }
            if (model.state.value.cues.any { it is com.snacks.player.tv.playback.ShownCue.Picture }) pictureAt += model.player.currentPosition
        }
        println("Default image subtitle: patches ${library.patches}, loaded $loaded, pictures at ${pictureAt.firstOrNull()}..${pictureAt.lastOrNull()}")
        assertEquals("Direct Play", "directPlay", playerModel()?.state?.value?.method)
        assertTrue("never a burned-in stream ($loaded)", loaded.isNotEmpty() && loaded.none { "burn" in it })
        assertEquals("one PATCH, asking for no subtitle (${library.patches})", 1, library.patches.size)
        assertTrue("it asked for none (${library.patches})", "\"subtitleId\":\"off\"" in library.patches.single())
        assertTrue("the PGS drawn from the file (${pictureAt.firstOrNull()})", pictureAt.isNotEmpty() && pictureAt.first() in 0L..2100L)
        assertEquals("the menu shows it chosen", "e0", chosenSubtitle())
        assertEquals("nothing asked of the server for subtitles", emptyList<String>(), library.sidecarPaths.toList())
        assertTrue("never a text cue (${seen.cues})", seen.cues.all { it == "PICTURE" })
    }

    /** A file with both an English SRT and an English PGS: the server's rule picks the SRT (text above image), shown from the file. */
    @Test
    fun aDefaultWithTextAndImageTracksKeepsTheText() {
        val library = AwkwardLibrary().apply {
            directFile = media("pgs-srt.mkv")
            busyEveryThird = false
            embeddedTracks = true
        }
        val seen = watchSubtitles(library, 3)
        assertEquals("Direct Play", "directPlay", playerModel()?.state?.value?.method)
        assertEquals("the SRT chosen", "e1", chosenSubtitle())
        assertTrue("shown from the file (${seen.cues})", "EMBEDDED ONE" in seen.cues)
        assertEquals("nothing PATCHed", 0, library.patches.size)
        assertEquals("nothing asked of the server for subtitles", emptyList<String>(), library.sidecarPaths.toList())
    }

    /**
     * Image subtitles are listed (as the desktop lists them: "Burned in" beside each) and chosen by asking the server to
     * burn them in: a PATCH at the playback's position, then the stream reloads on the server's answer. A refusal (422
     * subtitle_burnin_unavailable) says so and keeps what plays; Off goes back to the stream without them; a text track
     * then plays as a WebVTT, nothing asked of the server.
     */
    @Test
    fun imageSubtitlesAreListedAndBurnedInWhenChosen() {
        val library = AwkwardLibrary().apply { imageSubtitles = true; streamsRefused = true; busyEveryThird = false }
        launch(Start.PLAY_FILM, library)
        repeat(30) { if (playerModel()?.state?.value?.subtitles.isNullOrEmpty()) loaded() }
        fun model() = playerModel()!!
        fun menu() = model().state.value.subtitles
        fun chosen() = menu().firstOrNull { it.selected }?.id
        fun playing() = model().player.currentMediaItem?.localConfiguration?.uri?.toString().orEmpty()
        assertEquals(listOf("Off", "English (PGS)", "English", "English"), menu().map { it.label })
        assertEquals(listOf(null, "Burned in", "Burned in", null), menu().map { it.hint })
        // English (PGS): burned in.
        compose.runOnUiThread { model().selectSubtitle("pgs1") }
        repeat(2) { loaded() }
        assertTrue("asked of the server, at the playback's position (${library.patches})", library.patches.last().contains("\"subtitleId\":\"pgs1\"") && library.patches.last().contains("\"positionSeconds\":"))
        assertEquals("chosen", "pgs1", chosen())
        assertTrue("the burned stream plays (${playing()})", playing().contains("burn-pgs1"))
        // The VobSub: refused. A notice; English (PGS) still chosen and playing.
        compose.runOnUiThread { model().selectSubtitle("vob1") }
        repeat(2) { loaded() }
        assertEquals("the refusal said", "This subtitle can't be burned in here.", model().state.value.notice)
        assertEquals("still chosen", "pgs1", chosen())
        assertTrue("still the burned stream (${playing()})", playing().contains("burn-pgs1"))
        // Off: the stream without it.
        compose.runOnUiThread { model().selectSubtitle(null) }
        repeat(2) { loaded() }
        assertTrue("asked of the server (${library.patches})", library.patches.last().contains("\"subtitleId\":\"off\""))
        assertEquals("Off", null, chosen())
        assertTrue("the stream without it (${playing()})", playing().contains("main.m3u8"))
        // English (text): its WebVTT, nothing asked of the server.
        val asked = library.patches.size
        compose.runOnUiThread { model().selectSubtitle("srt1") }
        repeat(2) { loaded() }
        assertEquals("no PATCH", asked, library.patches.size)
        assertEquals("chosen", "srt1", chosen())
        repeat(20) { if (library.sidecarPaths.none { it.endsWith("/srt1.vtt") }) { settle(100); network() } }
        assertTrue("its WebVTT fetched by the app (${library.sidecarPaths})", library.sidecarPaths.any { it.endsWith("/srt1.vtt") })
    }

    /** A player made for a screen that is no longer on the stack (however it came to be made) asks for no session. */
    @Test
    fun aPlayerWhoseScreenHasLeftAsksForNoSession() {
        val (graph, server) = launch(Start.HOME)
        fun creates() = server.seen.count { it.method == "POST" && it.path.substringBefore('?').endsWith("playback/sessions") }
        for (live in listOf(false, true)) {
            val before = creates()
            val store = androidx.lifecycle.ViewModelStore()
            compose.runOnUiThread {
                val factory = object : androidx.lifecycle.ViewModelProvider.Factory {
                    @Suppress("UNCHECKED_CAST")
                    override fun <T : androidx.lifecycle.ViewModel> create(modelClass: Class<T>): T =
                        com.snacks.player.tv.ui.player.PlayerViewModel(ApplicationProvider.getApplicationContext(), graph, com.snacks.player.tv.ui.PlayRequest(1, "Dune: Part Two")) { live } as T
                }
                androidx.lifecycle.ViewModelProvider(store, factory)[com.snacks.player.tv.ui.player.PlayerViewModel::class.java]
            }
            repeat(2) { loaded() }
            if (live) assertTrue("its screen on the stack: a session asked for (${creates() - before})", creates() - before >= 1)
            else assertEquals("its screen off the stack: no session asked for", 0, creates() - before)
            compose.runOnUiThread { store.clear() }
            loaded()
        }
    }

    /**
     * The player's first session gone (its stream missing: the server forgot it), so it asks for a new one; the player
     * closed (Back) while that answer is on its way: the session it makes is ended as soon as it is named.
     */
    @Test
    fun aRecoverysSessionAnsweredAfterThePlayerClosedIsEnded() {
        val library = AwkwardLibrary().apply { busyEveryThird = false }
        val creates = java.util.concurrent.atomic.AtomicInteger()
        val gate = java.util.concurrent.CountDownLatch(1)
        val (_, server) = launch(Start.FILM, library, server = { fake ->
            fake.media = { seen: FakeSnacks.Seen ->
                if (seen.method == "POST" && seen.path.substringBefore('?').endsWith("playback/sessions") && creates.incrementAndGet() == 2) {
                    gate.await(10, java.util.concurrent.TimeUnit.SECONDS)
                }
                library.answer(seen)
            }
        })
        assertTrue("on Play (${focusLabel()})", focusLabel() == "Play" || focusLabel() == "Resume")
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        repeat(100) { if (creates.get() < 2) { network(); settle(100) } }
        assertEquals("a second session asked for (the first one's stream is missing)", 2, creates.get())
        back()
        loaded()
        assertTrue("the title page again (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
        gate.countDown()
        repeat(3) { loaded() }
        quiet(server)
        val made = library.sessionsMade
        assertTrue("the second session was made (${made})", made.size == 2)
        assertEquals("every session ended or gone (made $made)", made.keys, library.sessionsEnded.toSet())
    }

    /**
     * Each way to the next episode, then Back: Up Next taken (its countdown running out and Select on the card both call
     * playNext; the test's playback never reaches the end where the card shows) and autoplay at the end with no card
     * (skipCredits ends the title the same way as its end).
     */
    @Test
    fun eachWayToTheNextEpisodeKeepsOnePlayerAndEndsEveryPlayback() {
        chain("Up Next taken", 1, { it.playNext() }, ::back)
        chain("autoplay at the end, no card", 1, { it.skipCredits() }, ::back)
    }

    @Test
    fun threeHopsThenBackKeepOnePlayerAndEndEveryPlayback() {
        chain("three hops by Up Next, then Back", 3, { it.playNext() }, ::back)
        chain("three hops by autoplay, then Back", 3, { it.skipCredits() }, ::back)
    }

    /**
     * The viewer's subtitle choice carried to the next episode (track-carry.js), by Up Next and by autoplay: Japanese
     * chosen on episode 24 is Japanese on 25. With one version, the matched id goes into 25's create, its version named
     * (the server picks the method once); with several, the create is the plain one and the choice is switched onto the
     * session after it (matchOnSession).
     */
    @Test
    fun aSubtitleChosenIsCarriedToTheNextEpisodeByUpNextAndByAutoplay() {
        val hops = listOf<Pair<String, (com.snacks.player.tv.ui.player.PlayerViewModel) -> Unit>>("Up Next" to { it.playNext() }, "autoplay" to { it.skipCredits() })
        for (versions in listOf(1, 2)) for ((how, hop) in hops) {
            val what = "$versions version(s), by $how"
            val library = AwkwardLibrary().apply { continueIds = listOf(24, 1, 2); busyEveryThird = false; streamsRefused = true; carryVersions = versions }
            launch(Start.HOME, library)
            repeat(3) { if (!focusLabel().startsWith("card Continue Watching")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertEquals("$what: episode 24 plays", 24, playingItem())
            repeat(80) { if (playerModel()?.state?.value?.method.isNullOrEmpty()) { network(); settle(100) } }
            playerModel()!!.let { model -> compose.runOnUiThread { model.selectSubtitle("e4") } }
            settle(300)
            assertEquals("$what: Japanese chosen on 24", "e4", playerModel()?.state?.value?.subtitles?.firstOrNull { it.selected }?.id)
            playerModel()!!.let { model -> compose.runOnUiThread { hop(model) } }
            repeat(80) { if (playingItem() != 25 || playerModel()?.state?.value?.method.isNullOrEmpty()) { network(); settle(100) } }
            assertEquals("$what: episode 25 plays", 25, playingItem())
            val create = library.creates.firstOrNull { it.contains("\"itemId\":25") }.orEmpty()
            if (versions == 1) {
                assertTrue("$what: 25's create asks for its Japanese subtitle, its version named ($create)", create.contains("\"subtitleId\":\"e4\"") && create.contains("\"versionId\":250"))
                assertTrue("$what: no audio asked for, none chosen ($create)", !Regex("\"audioIndex\":\\d").containsMatchIn(create))
            } else {
                assertTrue("$what: the plain create ($create)", create.isNotEmpty() && !Regex("\"subtitleId\":\"|\"versionId\":\\d").containsMatchIn(create))
            }
            settle(300)
            assertEquals("$what: Japanese on 25", "e4", playerModel()?.state?.value?.subtitles?.firstOrNull { it.selected }?.id)
            leave()
        }
    }

    /**
     * An audio choice carried in (as Up Next and autoplay pass it: Japanese 5.1 AC-3) to a title in one version: its
     * matched index goes into the create (2), the version named.
     */
    @Test
    fun anAudioChoiceCarriedToATitleInOneVersionGoesIntoItsCreate() {
        val library = AwkwardLibrary().apply { busyEveryThird = false; streamsRefused = true; carryVersions = 1 }
        launch(Start.HOME, library)
        val carry = com.snacks.player.tv.playback.TrackCarry.Choice(com.snacks.player.tv.playback.TrackCarry.describeAudio("jpn", 6, "ac3"), null)
        compose.runOnUiThread {
            com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Player(com.snacks.player.tv.ui.PlayRequest(25, "Severance", null, 0.0, carry = carry, playingLanguage = "jpn")))
        }
        repeat(80) { if (playerModel()?.state?.value?.method.isNullOrEmpty()) { network(); settle(100) } }
        val create = library.creates.firstOrNull { it.contains("\"itemId\":25") }.orEmpty()
        assertTrue("Japanese 5.1 asked for by its index, the version named ($create)", create.contains("\"audioIndex\":2") && create.contains("\"versionId\":250"))
        leave()
    }

    /**
     * An audio choice carried in (Japanese 5.1 AC-3) to a title in two versions, played Direct Play from a file with
     * English stereo and Japanese 5.1: the create is the plain one, and once the player has the file's tracks it switches
     * to the Japanese one (the session's own track of that language, nearest in channels).
     */
    @Test
    fun anAudioChoiceCarriedToATitleInSeveralVersionsIsSwitchedToOnceTheFilesTracksAreKnown() {
        val library = AwkwardLibrary().apply {
            busyEveryThird = false
            carryVersions = 2
            directFile = NavigationFuzzTest::class.java.getResourceAsStream("/media/two-audio.mkv")!!.readBytes()
            directSeconds = 3.0
        }
        launch(Start.HOME, library)
        val carry = com.snacks.player.tv.playback.TrackCarry.Choice(com.snacks.player.tv.playback.TrackCarry.describeAudio("jpn", 6, "ac3"), null)
        compose.runOnUiThread {
            com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Player(com.snacks.player.tv.ui.PlayRequest(25, "Severance", null, 0.0, carry = carry, playingLanguage = "jpn")))
        }
        repeat(80) { if (playerModel()?.state?.value?.method.isNullOrEmpty()) { network(); settle(100) } }
        val create = library.creates.firstOrNull { it.contains("\"itemId\":25") }.orEmpty()
        assertTrue("the plain create ($create)", create.isNotEmpty() && !Regex("\"audioIndex\":\\d|\"versionId\":\\d").containsMatchIn(create))
        fun japanese(): Boolean = playerModel()?.player?.trackSelectionParameters?.overrides?.values?.any { override ->
            override.mediaTrackGroup.type == androidx.media3.common.C.TRACK_TYPE_AUDIO &&
                override.trackIndices.any { override.mediaTrackGroup.getFormat(it).language == "ja" && override.mediaTrackGroup.getFormat(it).channelCount == 6 }
        } == true
        repeat(80) { if (!japanese()) { network(); settle(100) } }
        assertTrue("the player switched to the Japanese 5.1 track (${playerModel()?.player?.trackSelectionParameters?.overrides})", japanese())
        leave()
    }

    /**
     * The profile's preferred audio language (Japanese) on a title opened from the app, nothing carried in, played Direct
     * Play from a file whose default track is another (English stereo, then Japanese 5.1): the create names no track, the
     * server chooses the Japanese one, and the player, which reads the file's own tracks, plays it.
     */
    @Test
    fun thePreferredAudioLanguagePlaysInDirectPlayWhereTheFilesDefaultTrackIsAnother() {
        val (create, japanese) = playTwoAudio("""{"audioLanguage":"jpn"}""")
        assertTrue("no audio asked for: the server applies the preference ($create)", create.isNotEmpty() && !Regex("\"audioIndex\":\\d").containsMatchIn(create))
        assertTrue("the player switched to the Japanese 5.1 track, the session's", japanese)
    }

    /** A preferred language that is the file's default track's (English), or none: the player stays on the default. */
    @Test
    fun aPreferenceForTheDefaultTracksLanguageOrNoneKeepsTheFilesDefaultTrackInDirectPlay() {
        for (preferences in listOf("""{"audioLanguage":"eng"}""", "{}")) {
            assertFalse("$preferences: no switch to the Japanese track", playTwoAudio(preferences).second)
        }
    }

    /**
     * A quality asked of the server while the viewer's own pick plays (Japanese, chosen in the player's Audio menu over the
     * file's default English, Direct Play): the PATCH names that track, so the stream the server makes again carries it,
     * and the Japanese track still plays after the reload.
     */
    @Test
    fun aQualityChangeKeepsTheAudioTrackPlaying() {
        val library = AwkwardLibrary().apply {
            busyEveryThird = false
            carryVersions = 1
            directFile = NavigationFuzzTest::class.java.getResourceAsStream("/media/two-audio.mkv")!!.readBytes()
            directSeconds = 3.0
        }
        val (_, fake) = launch(Start.HOME, library)
        fun filesServed() = fake.seen.map { it.path.substringBefore('?') }.filter { it.startsWith("/files/") }.distinct()
        compose.runOnUiThread {
            com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Player(com.snacks.player.tv.ui.PlayRequest(25, "Severance", null, 0.0)))
        }
        repeat(80) { if (playerModel()?.state?.value?.method.isNullOrEmpty()) { network(); settle(100) } }
        val audio = androidx.media3.common.C.TRACK_TYPE_AUDIO
        fun japaneseAt(): String? = playerModel()?.player?.currentTracks?.groups?.withIndex()?.firstNotNullOfOrNull { (g, group) ->
            if (group.type != audio) null else (0 until group.length).firstOrNull { group.getTrackFormat(it).language == "ja" }?.let { "$g:$it" }
        }
        fun japanese(): Boolean = playerModel()?.player?.trackSelectionParameters?.overrides?.values?.any { override ->
            override.mediaTrackGroup.type == audio && override.trackIndices.any { override.mediaTrackGroup.getFormat(it).language == "ja" }
        } == true
        val model = playerModel()!!
        // (Paused, as the viewer may be in the menus: the 3 s file never reaches its end and the next episode meanwhile.)
        compose.runOnUiThread { model.player.playWhenReady = false }
        // (This test device decodes nothing: the player drops Direct Play once and makes the session again, which the fake
        // answers Direct Play all the same. The viewer acts on that session, once its tracks are known.)
        repeat(80) { if (library.creates.size < 2) { network(); settle(100) } }
        repeat(80) { if (japaneseAt() == null) { network(); settle(100) } }
        assertFalse("English plays first: the file's default (the precondition)", japanese())
        compose.runOnUiThread { model.selectAudio(japaneseAt()) }
        assertTrue("the viewer's pick: Japanese", japanese())
        val served = filesServed().size
        compose.runOnUiThread { model.chooseQuality(com.snacks.player.tv.playback.QualityAction.Patch("720")) }
        repeat(80) { if (library.patches.isEmpty()) { network(); settle(50) } }
        val patch = library.patches.firstOrNull().orEmpty()
        assertTrue("the PATCH names the track playing, Japanese ($patch)", patch.contains("\"quality\":\"720\"") && patch.contains("\"audioIndex\":2"))
        // The stream made again (a new session, its file at a new URL): once its tracks are known, the Japanese one plays on.
        repeat(80) { if (filesServed().size <= served) { network(); settle(50) } }
        assertEquals("the file reloaded from the new session (${filesServed()})", served + 1, filesServed().size)
        repeat(80) { if (japaneseAt() == null) { network(); settle(50) } }
        assertTrue("the Japanese track still plays after the reload (${playerModel()?.player?.trackSelectionParameters?.overrides})", japanese())
        leave()
    }

    /**
     * Episode 25 opened from the app with the profile's [preferences] (no carried choice), played Direct Play from
     * two-audio.mkv (English stereo AAC, the default, then Japanese 5.1 AC-3): its create's body, and whether the player
     * switched to the Japanese track once the file's tracks were known.
     */
    private fun playTwoAudio(preferences: String): Pair<String, Boolean> {
        val library = AwkwardLibrary().apply {
            busyEveryThird = false
            carryVersions = 1
            this.preferences = preferences
            directFile = NavigationFuzzTest::class.java.getResourceAsStream("/media/two-audio.mkv")!!.readBytes()
            directSeconds = 3.0
        }
        launch(Start.HOME, library)
        compose.runOnUiThread {
            com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Player(com.snacks.player.tv.ui.PlayRequest(25, "Severance", null, 0.0)))
        }
        repeat(80) { if (playerModel()?.state?.value?.method.isNullOrEmpty()) { network(); settle(100) } }
        assertEquals("Direct Play", "directPlay", playerModel()?.state?.value?.method)
        fun tracksKnown(): Boolean = playerModel()?.player?.currentTracks?.groups?.any { it.type == androidx.media3.common.C.TRACK_TYPE_AUDIO } == true
        fun japanese(): Boolean = playerModel()?.player?.trackSelectionParameters?.overrides?.values?.any { override ->
            override.mediaTrackGroup.type == androidx.media3.common.C.TRACK_TYPE_AUDIO &&
                override.trackIndices.any { override.mediaTrackGroup.getFormat(it).language == "ja" && override.mediaTrackGroup.getFormat(it).channelCount == 6 }
        } == true
        // (Only until the tracks are known: the switch is made as they are, and the 3 s file soon ends.)
        repeat(80) { if (!tracksKnown()) { network(); settle(100) } }
        assertTrue("the player read the file's audio tracks", tracksKnown())
        val result = library.creates.firstOrNull { it.contains("\"itemId\":25") }.orEmpty() to japanese()
        leave()
        return result
    }

    @Test
    fun aChainToTheLastEpisodesEndKeepsOnePlayerAndEndsEveryPlayback() {
        // Four hops (to season two's second episode, the last), then its end: nothing next, the player closes.
        chain("to the last episode, then its end", 4, { it.skipCredits() }, close = { playerModel()!!.let { player -> compose.runOnUiThread { player.skipCredits() } } })
    }

    /**
     * Up Next's countdown running out by itself, twice, then Back: the episodes play Direct Play from a 40 s file whose
     * credits start at 1 s, so the card comes once the controls hide and its countdown runs out while the file still plays.
     */
    @Test
    fun theUpNextCountdownRunningOutKeepsOnePlayerAndEndsEveryPlayback() {
        val hops = chain("the countdown run out twice, then Back", 2, { }, ::back, frames = 1700) {
            directFile = media("srt-40s.mkv")
            episodesDirect = true
        }
        println("Countdown hops: " + hops.joinToString { "${it.countdowns} at ${it.positionMs} ms" })
        hops.forEachIndexed { n, hop ->
            assertTrue("hop ${n + 1}: the countdown ran down (${hop.countdowns})", hop.countdowns.isNotEmpty() && hop.countdowns.first() >= 9 && hop.countdowns.last() <= 2)
            assertTrue("hop ${n + 1}: by the countdown, while the file still played (at ${hop.positionMs} ms of 40 s)", hop.positionMs in 10_000L..30_000L)
        }
    }

    /** Select on the Up Next card's Play now while its countdown runs (the key, as on the remote), twice, then Back. */
    @Test
    fun selectOnTheUpNextCardKeepsOnePlayerAndEndsEveryPlayback() {
        val hops = chain("Select on the card twice, then Back", 2, { }, ::back, frames = 1700, selectOnCard = true) {
            directFile = media("srt-40s.mkv")
            episodesDirect = true
        }
        println("Select hops: " + hops.joinToString { "${it.countdowns} at ${it.positionMs} ms" })
        hops.forEachIndexed { n, hop ->
            assertTrue("hop ${n + 1}: by Select while the countdown ran, before it ran out (${hop.countdowns})", hop.countdowns.isNotEmpty() && hop.countdowns.last() >= 6)
        }
    }

    /**
     * Up Next moving on by its countdown and by Play now (Select in the countdown's last second, and Select early in it, at
     * 9), on the 40 s Direct Play file with no credits marked (Up Next 30 s before the end, as on every title without a
     * credits marker): the episode left tells the server the same thing every way, the position at the hop (the desktop's
     * playNext, auto and manual alike), and the server, judging it as it does (watched at 90 % or past the credits), keeps
     * it in progress every way.
     */
    @Test
    fun upNextsCountdownAndPlayNowLeaveTheEpisodeTheSame() {
        fun hop(bySelect: Boolean, pressAt: Int = 1): Pair<Double, Long> {
            var library: AwkwardLibrary? = null
            val hops = chain(if (bySelect) "Play now at $pressAt" else "the countdown", 1, { }, ::back, frames = 1700, selectOnCard = bySelect, selectAt = pressAt) {
                library = this
                directFile = media("srt-40s.mkv")
                episodesDirect = true
                episodeCredits = null
                endsJudged = true
            }
            val ends = library!!.endPositions.filter { it.first == 24 }
            assertEquals("${if (bySelect) "Play now" else "the countdown"}: episode 24's session ended once ($ends)", 1, ends.size)
            val told = ends.single().second?.toDoubleOrNull()
            assertTrue("${if (bySelect) "Play now" else "the countdown"}: the position at the hop told the server (${ends.single()})", told != null)
            assertTrue("${if (bySelect) "Play now" else "the countdown"}: never marked watched by the hop", 24 !in library!!.watched)
            return told!! to hops.single().positionMs
        }
        val (byCountdown, countdownAt) = hop(bySelect = false)
        val (bySelect, selectAt) = hop(bySelect = true)
        val (bySelectEarly, selectEarlyAt) = hop(bySelect = true, pressAt = 9)
        println("Up Next hops: the countdown told $byCountdown s (playhead $countdownAt ms), Play now told $bySelect s (playhead $selectAt ms), Play now early in the countdown told $bySelectEarly s (playhead $selectEarlyAt ms)")
        assertEquals("the countdown: the position at the hop", countdownAt / 1000.0, byCountdown, 1.0)
        assertEquals("Play now: the position at the hop", selectAt / 1000.0, bySelect, 1.0)
        assertEquals("Play now early in the countdown: the position at the hop", selectEarlyAt / 1000.0, bySelectEarly, 1.0)
        assertEquals("the same position either way, a second apart at most", byCountdown, bySelect, 1.5)
        assertTrue("Play now early in the countdown: before the countdown's end ($bySelectEarly s, the countdown's $byCountdown s)", bySelectEarly < byCountdown - 5)
        assertTrue("in progress (under 90 % of 40 s): $byCountdown, $bySelect, $bySelectEarly", byCountdown < 36.0 && bySelect < 36.0 && bySelectEarly < 36.0)
    }

    /**
     * The Up Next card in the player, its countdown running: Right along it to Watch credits, then Right again (tapped and
     * held) stays there; the walks see the card.
     */
    @Test
    fun rightAtTheUpNextCardsEndStaysOnIt() {
        val library = AwkwardLibrary().apply {
            continueIds = listOf(24, 1, 2); chainOn = true; busyEveryThird = false
            directFile = media("srt-40s.mkv")
            episodesDirect = true
        }
        launch(Start.HOME, library)
        repeat(3) { if (!focusLabel().startsWith("card Continue Watching")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        repeat(1000) { frame -> if (playerModel()?.state?.value?.countdown == null) { settle(16); if (frame % 6 == 0) network() } }
        assertTrue("the card counts down (${playerModel()?.state?.value?.countdown})", playerModel()?.state?.value?.countdown != null)
        assertEquals("the walks see the card (${focusedText()})", "up-next", panelNow())
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        assertTrue("Right: Watch credits (${focusedText()})", focusedText().contains("Watch credits"))
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        assertTrue("Right at the card's end: still on Watch credits (${focusedText()})", focusedText().contains("Watch credits"))
        hold(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 5)
        assertTrue("a held Right at the card's end: still on Watch credits (${focusedText()})", focusedText().contains("Watch credits"))
        assertEquals("still in the card", "up-next", panelNow())
        assertEquals("still the same episode", 24, playingItem())
    }

    /** Now Playing: Down along the queue to its last row, then Down again (tapped and held): focus stays on that last row. */
    @Test
    fun downOnTheQueuesLastRowStaysOnIt() {
        launch(Start.NOW_PLAYING)
        loaded()
        val rows = hasAnyAncestor(hasTestTag("now-playing-queue")) and hasClickAction()
        val count = compose.onAllNodes(rows).fetchSemanticsNodes().size
        assertTrue("a queue ($count rows)", count >= 2)
        compose.onAllNodes(rows)[0].requestFocus()
        settle(300)
        fun inQueue() = compose.onAllNodes(isFocused() and rows).fetchSemanticsNodes().isNotEmpty()
        assertTrue("in the queue", inQueue())
        // (The walks' rule sees it: a move out of the queue other than Left fails a walk.)
        assertEquals("the walks see the queue", "now-playing-queue", panelNow())
        repeat(count - 1) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        val last = focusedText()
        assertTrue("on the queue's last row ($last)", inQueue())
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertTrue("Down on the last row: still in the queue (${focusedText()})", inQueue())
        assertEquals("Down on the last row: still on it", last, focusedText())
        hold(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 10)
        loaded()
        assertTrue("a held Down on the last row: still in the queue (${focusedText()})", inQueue())
        assertEquals("a held Down on the last row: still on it", last, focusedText())
    }

    /**
     * The far edges the walks check, each reached once here: an album's last track (Down, Right), a show's episodes (Right)
     * and a show's and a film's last section (Down, Right): focus stays put, and the walks see the panel it is in.
     */
    @Test
    fun theFarEdgesOfTracksEpisodesAndATitlesLastSectionHold() {
        fun stays(where: String, tag: String, code: Int) {
            val was = focusedText() + focusLabel()
            key(code)
            assertEquals("$where: still in $tag after ${AndroidKeyEvent.keyCodeToString(code)} (${focusedText()})", tag, panelNow())
            if (code == AndroidKeyEvent.KEYCODE_DPAD_DOWN) assertEquals("$where: on the same element", was, focusedText() + focusLabel())
        }
        launch(Start.ALBUM)
        repeat(30) { if (panelNow() != "album-tracks") key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("on the album's tracks", "album-tracks", panelNow())
        repeat(30) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 120) }
        stays("the album's last track", "album-tracks", AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        stays("the album's last track", "album-tracks", AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        leave()
        for (start in listOf(Start.SHOW, Start.FILM)) {
            launch(start)
            if (start == Start.SHOW) {
                repeat(30) { if (panelNow() != "episode-rows") key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                assertEquals("on the show's episodes", "episode-rows", panelNow())
                stays("an episode", "episode-rows", AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
            }
            repeat(40) { if (panelNow() != "title-last-section") key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            assertEquals("$start: in the page's last section", "title-last-section", panelNow())
            stays("$start's last section", "title-last-section", AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            repeat(20) { stays("$start's last section", "title-last-section", AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            leave()
        }
    }

    /** Settings: in each section's rows, Down on the last row (tapped and held) stays on it, never into the section list. */
    @Test
    fun downOnASettingsSectionsLastRowStaysOnIt() {
        launch(Start.HOME)
        compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Settings) }
        loaded()
        val sections = listOf("Profile", "Playback", "Interface", "Server", "About")
        fun inList() = focusedText() in sections
        val ends = ArrayList<String>()
        for (section in sections) {
            repeat(8) {
                val at = sections.indexOf(focusedText())
                if (at != sections.indexOf(section)) key(if (at > sections.indexOf(section)) AndroidKeyEvent.KEYCODE_DPAD_UP else AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            }
            assertEquals("on $section in the list", section, focusedText())
            key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
            // (A section without rows keeps focus on its item.)
            if (inList()) continue
            assertEquals("$section: the walks see its rows", "settings-rows", panelNow())
            var last = ""
            repeat(30) {
                if (focusedText() != last) {
                    last = focusedText()
                    key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
                    assertTrue("$section: Down stays in its rows ($last -> ${focusedText()})", !inList() && !focusInBar())
                }
            }
            key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            assertEquals("$section: Down on its last row stays on it", last, focusedText())
            hold(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 10)
            loaded()
            assertEquals("$section: a held Down on its last row stays on it", last, focusedText())
            ends += "$section: $last"
            key(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
            assertEquals("$section: Left back to its item", section, focusedText())
        }
        println("Settings' last rows: $ends")
        assertTrue("sections with rows walked to their end ($ends)", ends.size >= 4)
    }

    /** A film's page: from Play, Right twice: My List, then Watched (no trailer here), one button a press, none skipped. */
    @Test
    fun fromPlayTwoRightsReachWatchedPastMyList() {
        launch(Start.FILM)
        assertTrue("on Play (${focusLabel()})", focusLabel() == "Play" || focusLabel() == "Resume")
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        assertEquals("one Right: My List", "My List", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        assertTrue("two Rights: Watched (${focusLabel()})", focusLabel() == "Mark watched" || focusLabel() == "Watched")
    }

    /**
     * The player's menu (Audio, or Speed where the title lists no sound tracks: the same panel): Back closes it and the
     * player stays, focus back on its button; a slow Back then leaves the player
     * for the title page. Back twice at once (80 ms apart, the second while the menu eases out) ends there too.
     */
    @Test
    fun backTwiceAtOnceFromThePlayersMenuEndsAsTwoSlowBacks() {
        var menuButton = "Audio"
        fun homeOrPlayerHasAudio() = compose.onAllNodes(hasText("Audio"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        fun openAudio() {
            // (A file that plays, as the subtitle tests have it: the controls and their menus are up.)
            launch(Start.FILM, AwkwardLibrary().apply { continueIds = listOf(26, 1, 2); busyEveryThird = false; directFile = media("srt-40s.mkv"); directSeconds = 40.0 })
            assertTrue("on Play (${focusLabel()})", focusLabel() == "Play" || focusLabel() == "Resume")
            tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            settle(300)
            assertTrue("the player", screens().last() is com.snacks.player.tv.ui.Screen.Player)
            settle(1200)
            key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            // (Audio where the title lists its sound tracks, else Speed: the same menu panel, the same close.)
            val name = if (homeOrPlayerHasAudio()) "Audio" else "Speed"
            repeat(7) { if (!focusLabel().startsWith(name)) key(AndroidKeyEvent.KEYCODE_DPAD_LEFT, 150) }
            repeat(7) { if (!focusLabel().startsWith(name)) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 150) }
            assertTrue("on $name (${focusLabel()})", focusLabel().startsWith(name))
            menuButton = name
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            settle(500)
            assertTrue("the menu open, focus in it (${focusLabel()})", focusLabel().startsWith("menu "))
        }
        // One Back: the menu closes and the player stays; a slow Back then leaves the player.
        openAudio()
        back()
        settle(800)
        assertTrue("one Back: the player stays (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Player)
        assertTrue("one Back: the menu closed, focus back on its button (${focusLabel()})", focusLabel().startsWith(menuButton))
        back()
        loaded()
        val slow = screens()
        assertTrue("a slow Back from the controls: the title page ($slow)", slow.last() is com.snacks.player.tv.ui.Screen.Detail)
        leave()
        // Back twice, 80 ms apart: where the two slow Backs ended.
        openAudio()
        back()
        settle(80)
        back()
        loaded()
        assertEquals("80 ms: the second Back as a slow one, out of the player", slow, screens())
    }

    /** A title page: Back from the player its Play opened, and Back again at once (the page's own Back: Home). */
    @Test
    fun backTwiceAtOnceFromATitlesPlayerEndsAsTwoSlowBacks() {
        twoBacksAtOnceEndAsTwoSlowOnes("a title's player") {
            // (Continue watching kept as it is: the Home it comes back to is the same both ways.)
            launch(Start.FILM, AwkwardLibrary().apply { continueIds = listOf(26, 1, 2) })
            assertTrue("on Play (${focusLabel()})", focusLabel() == "Play" || focusLabel() == "Resume")
            tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            settle(300)
            assertTrue("the player", screens().last() is com.snacks.player.tv.ui.Screen.Player)
            settle(1200)
        }
    }

    /** Home's stage: Back from the page its Details opened, and from the player its Play opened, and Back again at once. */
    @Test
    fun backTwiceAtOnceFromWhatTheStageOpenedEndsAsTwoSlowBacks() {
        fun stage(button: String) {
            launch(Start.HOME)
            toBar()
            key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            if (button == "Details") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
            assertTrue("on the stage's $button (${focusedText()})", if (button == "Details") focusedText() == "Details" else focusedText() != "Details" && !focusInBar())
            tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            settle(300)
        }
        twoBacksAtOnceEndAsTwoSlowOnes("the stage's Details") {
            stage("Details")
            assertTrue("a title page", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
        }
        twoBacksAtOnceEndAsTwoSlowOnes("the stage's Play") {
            stage("Play")
            assertTrue("the player", screens().last() is com.snacks.player.tv.ui.Screen.Player)
            settle(1200)
        }
    }

    /**
     * Details on an episode (the stage's, or a Continue watching card's Go to details) opens its show's page on that
     * episode: its season's episodes shown and focus on its row (scrolled on when it is far down the page), Up and Down on
     * to the episodes beside it; Back returns to Home where Details was chosen.
     */
    @Test
    fun detailsOnAnEpisodeOpensItsShowsPageOnThatEpisode() {
        fun shown(text: String) = compose.onAllNodes(hasText(text), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        // The stage's Details on a season two episode (29, S2 · E2).
        val library = AwkwardLibrary().apply { continueIds = listOf(29, 1, 2) }
        launch(Start.HOME, library)
        assertTrue("the stage shows episode 29", homeModel()?.hero?.value?.item?.id == 29)
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        repeat(3) { if (focusedText() != "Details") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on the stage's Details", "Details", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertEquals("the show's page", com.snacks.player.tv.ui.Screen.Detail(20, com.snacks.player.tv.ui.EpisodeLanding(29, 2, 21)), screens().last())
        assertEquals("focus on the episode's row", "episode S2 · E2", focusLabel())
        assertTrue("its season's episodes (season two's)", shown("Second Start") && !shown("Good News About Hell"))
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        assertEquals("Up: the episode before it", "episode S2 · E1", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertEquals("Down: back on it", "episode S2 · E2", focusLabel())
        back()
        loaded()
        assertEquals("Back: Home", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
        assertEquals("Back: on the stage's Details", "Details", focusedText())
        leave()
        // A Continue watching card's Go to details, the episode far down season one (66, S1 · E9).
        val long = AwkwardLibrary().apply { longSeasonOne = true; continueIds = listOf(66, 1, 2) }
        launch(Start.HOME, long)
        val card = focusLabel()
        assertTrue("on Continue's first card ($card)", card.startsWith("card Continue Watching #0"))
        hold(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 12)
        settle(600)
        repeat(3) { if (focusLabel() != "menu Go to details") key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("on Go to details", "menu Go to details", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertEquals("the show's page", com.snacks.player.tv.ui.Screen.Detail(20, com.snacks.player.tv.ui.EpisodeLanding(66, 1, 21)), screens().last())
        assertEquals("focus on the episode's row", "episode S1 · E9", focusLabel())
        val row = compose.onAllNodes(isFocused()).fetchSemanticsNodes().last().boundsInRoot
        val screen = compose.onAllNodes(isRoot())[0].fetchSemanticsNode().boundsInRoot
        assertTrue("its row on the screen ($row)", row.height > 0f && row.top >= screen.top && row.bottom <= screen.bottom)
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertEquals("Down: the episode after it", "episode S1 · E10", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        assertEquals("Up: the episode before it", "episode S1 · E8", focusLabel())
        back()
        loaded()
        assertEquals("Back: Home", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
        assertEquals("Back: on its card", card, focusLabel())
    }

    /**
     * A direction's press with no card that way (Right on a row's last card): nothing in the app takes it, and focus stays.
     * Timing builds' `edgekeys` then take it in the activity (the window's search of its Views is not made): a direction's
     * press only, not Select nor a release; without the switch, nothing is taken.
     */
    @Test
    fun aDirectionWithNoCardThatWayMovesNothingAndEdgekeysTakeIt() {
        launch(Start.HOME, AwkwardLibrary().apply { continueIds = listOf(26, 1, 2) })
        repeat(3) { if (!focusLabel().startsWith("card Continue Watching")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        repeat(4) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        val end = focusLabel()
        assertEquals("on the row's last card", "row:continue:2:2", homeModel()?.focus?.key)
        val activity = compose.activity
        fun press(code: Int) = AndroidKeyEvent(SystemClock.uptimeMillis(), SystemClock.uptimeMillis(), AndroidKeyEvent.ACTION_DOWN, code, 0)
        try {
            com.snacks.player.tv.PerfSwitches.apply(true, "edgekeys")
            var tookIt = false
            compose.runOnUiThread { tookIt = activity.window.decorView.dispatchKeyEvent(press(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)) }
            settle(400)
            assertTrue("nothing in the app takes Right at the row's end", !tookIt)
            assertEquals("focus stays on the last card", end, focusLabel())
            var taken = false
            compose.runOnUiThread { taken = com.snacks.player.tv.EdgeKeys.taken(activity, press(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)) }
            assertTrue("`edgekeys`: the activity takes it", taken)
            compose.runOnUiThread { taken = com.snacks.player.tv.EdgeKeys.taken(activity, press(AndroidKeyEvent.KEYCODE_DPAD_CENTER)) }
            assertTrue("not Select", !taken)
            compose.runOnUiThread { taken = com.snacks.player.tv.EdgeKeys.taken(activity, AndroidKeyEvent(SystemClock.uptimeMillis(), SystemClock.uptimeMillis(), AndroidKeyEvent.ACTION_UP, AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 0)) }
            assertTrue("not a release", !taken)
            com.snacks.player.tv.PerfSwitches.apply(true, "")
            compose.runOnUiThread { taken = com.snacks.player.tv.EdgeKeys.taken(activity, press(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)) }
            assertTrue("without the switch: not taken", !taken)
        } finally {
            com.snacks.player.tv.PerfSwitches.apply(true, "")
        }
    }

    /**
     * Home's stage shows Home's titles only. An artist focused in Music's Artists never becomes its title: back on Home
     * by the bar's Home, and by Search (a result opened, then Back, Back, Back), the stage shows the title it showed
     * before the tab, and Down from the Home tab goes to that title's Play. So with a card of My List focused (only
     * focused), then Back to its tab and a slow Back to Home.
     */
    @Test
    fun homesStageKeepsItsTitleAfterATabsGrid() {
        fun toAnArtist() {
            launch(Start.HOME, AwkwardLibrary().apply { continueIds = listOf(26, 1, 2) })
            loaded()
            assertEquals("the stage on Home's first card", 26, homeModel()?.hero?.value?.item?.id)
            toBar()
            repeat(6) { if (focusedText() != "Music") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            assertEquals("on Music", "Music", focusedText())
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            compose.runOnUiThread { homeModel()!!.selectMusic("artist") }
            loaded()
            repeat(4) { if (!onGridCard()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            assertTrue("on an artist (${focusLabel()})", onGridCard() && homeModel()?.state?.value?.library?.firstOrNull()?.type == "artist")
            // (Longer than the stage's settle after a card's focus.)
            settle(800)
        }
        fun stageAsBefore(how: String) {
            assertEquals("$how: Home", com.snacks.player.tv.ui.home.Tab.Home, homeModel()?.state?.value?.tab)
            assertEquals("$how: Home on top", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
            val shown = homeModel()?.hero?.value?.item
            assertEquals("$how: the stage shows Home's title, not the artist (${shown?.type} ${shown?.title})", 26, shown?.id)
            repeat(3) { if (!focusInBar()) key(AndroidKeyEvent.KEYCODE_DPAD_UP) }
            repeat(8) { if (focusedText() != "Home") key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
            assertEquals("$how: on the Home tab", "Home", focusedText())
            key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            val play = focusedText()
            assertTrue("$how: Down from the Home tab on the stage's Play ($play, ${focusLabel()})", !focusInBar() && !focusLabel().startsWith("card ") && (play.startsWith("Play") || play.startsWith("Resume")))
            assertEquals("$how: that Play is Home's title's", 26, homeModel()?.hero?.value?.item?.id)
        }
        // By the bar: Up to it, Home, Select.
        toAnArtist()
        toBar()
        repeat(8) { if (focusedText() != "Home") key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        stageAsBefore("by the bar")
        leave()
        // By Search: a result opened, Back to Search, then Back and Back at once.
        toAnArtist()
        toBar()
        repeat(8) { if (focusedText() != "Search") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertEquals("Search open", com.snacks.player.tv.ui.Screen.Search, screens().last())
        for (letter in listOf("M", "A")) {
            val nodes = compose.onAllNodes(hasText(letter) and hasClickAction())
            val left = nodes.fetchSemanticsNodes().withIndex().minByOrNull { it.value.boundsInRoot.left }!!.index
            nodes[left].requestFocus()
            settle(100)
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        }
        loaded()
        repeat(8) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("a result open (${screens()})", screens().size == 3)
        back()
        loaded()
        back()
        settle(60)
        back()
        loaded()
        stageAsBefore("by Search, Back after Back")
        leave()
        // By My List: Home's first Continue card, Up to the Home tab, My List, its second card (focused only), Back to the
        // tab, a slow Back to Home.
        launch(Start.HOME, AwkwardLibrary().apply { continueIds = listOf(26, 1, 2) })
        loaded()
        repeat(3) { if (!focusLabel().startsWith("card Continue Watching")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        settle(800)
        assertEquals("on Continue's first card, the stage reads it", 26, homeModel()?.hero?.value?.item?.id)
        toBar()
        repeat(8) { if (focusedText() != "Home") key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
        repeat(6) { if (focusedText() != "My List") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on My List", "My List", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        repeat(4) { if (!onGridCard()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        repeat(6) { if (gridIndex() != 0) key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
        val firstCard = focusLabel()
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        assertTrue("on My List's second card (${focusLabel()})", onGridCard() && focusLabel() != firstCard && homeModel()?.focus?.key?.startsWith("grid:") == true)
        settle(800)
        back()
        loaded()
        assertTrue("Back: on the My List tab (${focusedText()})", focusInBar() && focusedText() == "My List")
        back()
        loaded()
        stageAsBefore("by My List")
    }

    /**
     * The stage on an episode has My List for its show, as a show's own: it reads the show's (on My List here), and each
     * press puts the show on or off My List on the server. The show put on My List on its own stage (its card beside
     * the episode's): back on the episode, its stage reads so at once.
     */
    @Test
    fun theStageOnAnEpisodeHasItsShowsMyList() {
        val library = AwkwardLibrary().apply { continueIds = listOf(26, 1, 2) }
        val (_, fake) = launch(Start.HOME, library)
        assertTrue("the stage shows episode 26", homeModel()?.hero?.value?.item?.id == 26)
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        repeat(3) { if (!focusedText().endsWith("My List")) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on My List: the show is on it", "✓  My List", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("the show off My List on the server", 20 !in library.myList)
        assertEquals("the stage shows it", "+  My List", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("the show on My List again", 20 in library.myList)
        assertEquals("the stage shows it", "✓  My List", focusedText())
        assertEquals("two writes, both the show's", 2, fake.requests("/api/media/v1/items/20/state").size)
        assertTrue("none the episode's", fake.requests("/api/media/v1/items/26/state").isEmpty())

        // The show not on My List, its card beside the episode's: put on My List on its own stage.
        leave()
        val offList = AwkwardLibrary().apply { continueIds = listOf(26, 20, 1); myList -= 20 }
        val (_, offServer) = launch(Start.HOME, offList)
        assertTrue("the stage shows episode 26", homeModel()?.hero?.value?.item?.id == 26)
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        repeat(3) { if (!focusedText().endsWith("My List")) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("the episode's stage: the show not on My List", "+  My List", focusedText())
        repeat(3) { if (!focusLabel().startsWith("card Continue Watching")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        repeat(3) { if (homeModel()?.focus?.key != "row:continue:1:20") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on the show's card", "row:continue:1:20", homeModel()?.focus?.key)
        assertTrue("the stage shows the show", homeModel()?.hero?.value?.item?.id == 20)
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        repeat(3) { if (!focusedText().endsWith("My List")) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("the show's own stage: not on My List", "+  My List", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("the show on My List on the server", 20 in offList.myList)
        assertEquals("the show's own stage shows it", "✓  My List", focusedText())
        repeat(3) { if (!focusLabel().startsWith("card Continue Watching")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        repeat(3) { if (homeModel()?.focus?.key != "row:continue:0:26") key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
        assertEquals("on the episode's card", "row:continue:0:26", homeModel()?.focus?.key)
        assertTrue("the stage shows episode 26 again", homeModel()?.hero?.value?.item?.id == 26)
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        repeat(3) { if (!focusedText().endsWith("My List")) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("the episode's stage: the show on My List at once", "✓  My List", focusedText())
        assertEquals("one write, the show's", 1, offServer.requests("/api/media/v1/items/20/state").size)
    }

    /**
     * Trailer asks first ("Watch the trailer on YouTube?", Cancel current): Cancel and Back put focus back on Trailer with
     * nothing asked of the app-leaving launcher; Select twice at once on Trailer never leaves (the second press lands on
     * the question's Cancel); only Open YouTube asks to leave, once, and in a test run nothing starts.
     */
    @Test
    fun trailerAsksBeforeLeavingAndOnlyOpenYouTubeLeaves() {
        fun question() = compose.onAllNodes(hasTestTag("trailer-dialog"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        youtubeOnTheBox("Way9Dexny3w")
        launch(Start.FILM)
        repeat(4) { if (focusedText() != "Trailer") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on Trailer", "Trailer", focusedText())
        val asked = com.snacks.player.tv.LeaveApp.asked
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        assertTrue("Trailer asks", question())
        assertEquals("focus on Cancel", "dialog Cancel", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(400)
        assertTrue("Cancel: the question gone", !question())
        assertEquals("Cancel: focus on Trailer", "Trailer", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        assertTrue("Trailer asks again", question())
        back()
        settle(400)
        assertTrue("Back: the question gone", !question())
        assertEquals("Back: focus on Trailer", "Trailer", focusedText())
        assertEquals("nothing asked to leave", asked, com.snacks.player.tv.LeaveApp.asked)
        // Select twice at once: the second press is the question's Cancel.
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(120)
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(600)
        assertTrue("two Selects at once: no question left up", !question())
        assertEquals("two Selects at once: nothing asked to leave", asked, com.snacks.player.tv.LeaveApp.asked)
        assertEquals("focus on Trailer", "Trailer", focusedText())
        // Open YouTube: one ask to leave; a test run starts nothing.
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        assertEquals("on Open YouTube", "dialog Open YouTube", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(400)
        assertEquals("Open YouTube asked to leave once", asked + 1, com.snacks.player.tv.LeaveApp.asked)
        assertEquals("a test run starts nothing", null, shadowOf(compose.activity).nextStartedActivity)
        assertTrue("the page still up", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
    }

    /** The Fire TV YouTube app on the box, answering the trailer [key]'s watch link: the title page shows Trailer. */
    private fun youtubeOnTheBox(key: String) {
        val link = android.net.Uri.parse(com.snacks.player.tv.data.Trailers.watchUrl(key))
        val watch = android.content.Intent(android.content.Intent.ACTION_VIEW, link).setPackage(com.snacks.player.tv.data.Trailers.PACKAGES.first())
        val app = android.content.pm.ResolveInfo().apply { activityInfo = android.content.pm.ActivityInfo().apply { packageName = watch.`package`; name = "Watch" } }
        shadowOf(ApplicationProvider.getApplicationContext<android.app.Application>().packageManager).addResolveInfoForIntent(watch, app)
    }

    /**
     * A long press on an episode row opens its quick menu (Play, Mark as watched): Mark as watched marks it on the server
     * and its row shows it in place, focus back on the row; Mark as unwatched takes it off again. Select twice at once on
     * Mark writes once. A short press on the row still plays it.
     */
    @Test
    fun anEpisodeRowsLongPressMarksItWatchedAndUnwatchedInPlace() {
        val library = AwkwardLibrary()
        val (_, fake) = launch(Start.SHOW, library)
        repeat(8) { if (!focusLabel().startsWith("episode ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("on the first episode", "episode S1 · E1", focusLabel())
        val rowAt = compose.onAllNodes(isFocused()).fetchSemanticsNodes().last().boundsInRoot
        fun checks() = compose.onAllNodes(hasText("✓"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).size
        val before = checks()
        fun menuTo(entry: String) {
            hold(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 12)
            settle(600)
            assertEquals("its menu, on Play", "menu Play", focusLabel())
            repeat(2) { if (focusLabel() != "menu $entry") key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            assertEquals("on $entry", "menu $entry", focusLabel())
        }
        menuTo("Mark as watched")
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("marked watched on the server", 24 in library.watched)
        assertEquals("its row shows it", before + 1, checks())
        // (Focus never left the row in the page's own window, so its label is not written again: its place is checked. The
        // count line above the rows gains "· 2 left to watch", which can be a pixel taller.)
        val rowNow = compose.onAllNodes(isFocused()).fetchSemanticsNodes().last().boundsInRoot
        assertTrue("focus back on its row, where it was ($rowAt, $rowNow)", kotlin.math.abs(rowNow.top - rowAt.top) <= 1f && rowNow.height == rowAt.height)
        menuTo("Mark as unwatched")
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("unmarked on the server", 24 !in library.watched)
        assertEquals("its row shows it", before, checks())
        // Select twice at once on Mark as watched: one write.
        val writes = fake.requests("/api/media/v1/items/24/watched").size
        menuTo("Mark as watched")
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(120)
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertEquals("one write for two Selects", writes + 1, fake.requests("/api/media/v1/items/24/watched").size)
        assertTrue("watched", 24 in library.watched)
        // (The second Select went on to the row, as a quick menu's do: it played the episode.)
        if (screens().last() is com.snacks.player.tv.ui.Screen.Player) {
            settle(1200)
            back()
            loaded()
        }
        // (Focus on its row: still there, or back on it from its player, the page as Back from a player leaves it.)
        val rowLast = compose.onAllNodes(isFocused()).fetchSemanticsNodes().last().boundsInRoot
        assertEquals("on an episode row ($rowLast)", rowAt.height, rowLast.height)
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(300)
        assertTrue("a short press plays it", screens().last() is com.snacks.player.tv.ui.Screen.Player)
        settle(1200)
        leave()
        // E1 and E2 both watched: Mark as unwatched on E1 changes E1 alone (on the server, its row, the count line).
        fun shown(text: String) = compose.onAllNodes(hasText(text), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        val both = AwkwardLibrary().apply { markedWatchedElsewhere(24); markedWatchedElsewhere(25) }
        launch(Start.SHOW, both)
        repeat(8) { if (!focusLabel().startsWith("episode ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("on the first episode", "episode S1 · E1", focusLabel())
        val ticks = checks()
        assertTrue("one left to watch", shown("3 episodes · 1 left to watch"))
        menuTo("Mark as unwatched")
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("E1 unmarked on the server", 24 !in both.watched)
        assertTrue("E2 still watched on the server", 25 in both.watched)
        assertEquals("one tick less: E1's", ticks - 1, checks())
        assertTrue("two left to watch", shown("3 episodes · 2 left to watch"))
        leave()
        // The episode under way (E2) marked watched: the server's next episode is now season two's first, and the header
        // says so.
        fun header(prefix: String) = compose.onAllNodes(androidx.compose.ui.test.hasText(prefix, substring = true), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        val next = AwkwardLibrary()
        launch(Start.SHOW, next)
        repeat(8) { if (focusLabel() != "episode S1 · E2") key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("on E2", "episode S1 · E2", focusLabel())
        assertTrue("the header: E2 under way", header("S1 · E2 · "))
        hold(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 12)
        settle(600)
        assertEquals("its menu, on Resume", "menu Resume", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertEquals("on Mark as watched", "menu Mark as watched", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("E2 watched on the server", 26 in next.watched)
        assertTrue("the header: the next episode now season two's first", header("Next episode · S2 · E1 · Second Start"))
        assertTrue("no longer E2 under way", !header("S1 · E2 · "))
    }

    /**
     * A Continue watching card's quick menu has Mark as watched after Go to details and before Remove; it marks the title
     * watched on the server, focus going to the card beside it first (the card leaves the row as the server says).
     */
    @Test
    fun continueWatchingsQuickMenuMarksATitleWatched() {
        val library = AwkwardLibrary().apply { continueIds = listOf(26, 1, 2) }
        launch(Start.HOME, library)
        assertTrue("on Continue's first card (${focusLabel()})", focusLabel().startsWith("card Continue Watching #0"))
        hold(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 12)
        settle(600)
        assertEquals("on Play", "menu Play", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertEquals("then Go to details", "menu Go to details", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertEquals("then Mark as watched", "menu Mark as watched", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertEquals("then Remove", "menu Remove from Continue watching", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("marked watched on the server", 26 in library.watched)
        assertTrue("focus on a card of the row (${focusLabel()})", focusLabel().startsWith("card Continue Watching #"))
    }

    @Test
    fun comingIntoTheSeasonTabsLandsOnTheSelectedSeason() {
        launch(Start.SHOW)
        // Down from the title's buttons: the selected season (Season 1, the next episode's).
        repeat(3) { if (!focusLabel().startsWith("season ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("season Season 1", focusLabel())
        // Season 2 chosen.
        repeat(2) { if (focusLabel() != "season Season 2") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertEquals("Season 2 selected", "Season 2", selectedSeasonLabel())
        // Down to its first episode, then Up: its tab.
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertTrue("on Season 2's first episode (${focusLabel()})", focusLabel().startsWith("episode") && focusedText().contains("Second Start"))
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        assertEquals("Up from its first episode", "season Season 2", focusLabel())
        // Up to the buttons, then Down: its tab again.
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        assertTrue("on the buttons (${focusLabel()})", !focusLabel().startsWith("season "))
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertEquals("Down from the buttons", "season Season 2", focusLabel())
    }

    @Test
    fun backFromAnEpisodesPlayerKeepsItsRowsPlayDiscAndPlaysFromWhereItIs() {
        val library = AwkwardLibrary()
        val (graph, fake) = launch(Start.SHOW, library)
        repeat(14) { if (!focusedText().contains("Good News About Hell")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        back()
        repeat(2) { loaded() }
        assertTrue("on the episode (${focusedText()})", focusedText().contains("Good News About Hell"))
        assertEquals("its row reloaded with its progress", 60.0, episodeOnPage(24)?.userState?.positionSeconds ?: 0.0, 0.0)
        // The session's end reaches the server only now (its final position): the page follows it.
        library.playedTo[24] = 90.0
        compose.runOnUiThread { graph.stateChanges.touch() }
        repeat(2) { loaded() }
        assertEquals("its row follows the session's end", 90.0, episodeOnPage(24)?.userState?.positionSeconds ?: 0.0, 0.0)
        assertEquals("the focused row's play disc, once", 1, compose.onAllNodes(hasTestTag("play-disc"), useUnmergedTree = true).fetchSemanticsNodes().size)
        // Played again from the row: from where it is (no start at 0).
        val before = fake.requests("/api/media/v1/playback/sessions").size
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        val asked = fake.requests("/api/media/v1/playback/sessions").drop(before).firstOrNull { it.method == "POST" }
        assertTrue("a session asked for (${fake.requests("/api/media/v1/playback/sessions").size})", asked != null)
        assertTrue("from where it is (${asked!!.body})", !asked.body.contains("\"startPositionSeconds\":0"))
    }

    /**
     * A show's page kept under its player (its season as it was) shows, once back, every episode that played meanwhile as
     * the server now has it: the one played from its row and the next one autoplay went on to.
     */
    @Test
    fun aShowsPageKeptUnderItsPlayerShowsEveryEpisodeThatPlayed() {
        val library = AwkwardLibrary()
        val (graph, _) = launch(Start.SHOW, library)
        repeat(14) { if (!focusedText().contains("Good News About Hell")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on the first episode (${focusedText()})", focusedText().contains("Good News About Hell"))
        assertEquals("no progress yet on the next", 0.0, episodeOnPage(25)?.userState?.positionSeconds ?: 0.0, 0.0)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        // Its end: autoplay goes on to the next episode, which plays a while; then Back.
        playerModel()!!.let { compose.runOnUiThread { it.playNext(); graph.stateChanges.touch() } }
        loaded()
        back()
        repeat(2) { loaded() }
        assertTrue("back on the show's page (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
        assertEquals("the first episode as the server has it", library.playedTo[24] ?: 0.0, episodeOnPage(24)?.userState?.positionSeconds ?: 0.0, 0.0)
        assertTrue("the next episode played (${library.playedTo})", (library.playedTo[25] ?: 0.0) > 0.0)
        assertEquals("the next episode as the server has it", library.playedTo[25] ?: 0.0, episodeOnPage(25)?.userState?.positionSeconds ?: 0.0, 0.0)
    }

    /**
     * A playback from Continue watching ends by itself while the server's new row (its title moved to the row's far end)
     * arrives at any moment: before the player closes, in the frames of the screen change, while focus is being brought
     * back, and after. Focus always on that title's card, fully on screen, never on the bar.
     */
    @Test
    fun aPlaybackEndingWhileTheRowChangesAtAnyMomentBringsFocusToItsCard() {
        // Its title (an episode) moved to the far end; or its title (a film, the card focused and first) left the row at its
        // end: the card now in its place.
        val cases = listOf(
            Triple(listOf(26, 1, 2, 3, 24, 25), listOf(1, 2, 3, 24, 25, 26), 26),
            Triple(listOf(1, 26, 2, 3, 27), listOf(26, 2, 3, 27), 26),
        )
        // -1: before the player closes; 0..24: that many frames after it closes; 120: once Home is settled.
        val moments = (System.getenv("SNACKS_MOMENTS")?.split(",")?.map { it.toInt() }) ?: (listOf(-1) + (0..24) + listOf(120))
        val failed = ArrayList<String>()
        for ((before, after, expected) in cases) for (frames in moments) {
            val library = AwkwardLibrary().apply { continueIds = before }
            val (graph, _) = launch(Start.HOME, library)
            repeat(3) { if (!focusLabel().startsWith("card Continue Watching")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            val player = playerModel() ?: throw AssertionError("$frames: no player (${screens()})")
            fun rowArrives() {
                library.continueIds = after
                compose.runOnUiThread { graph.stateChanges.touch() }
            }
            if (frames < 0) {
                rowArrives()
                loaded()
            }
            compose.runOnUiThread { player.skipCredits() }
            if (frames >= 0) {
                repeat(frames) { settle(16) }
                rowArrives()
            }
            repeat(3) { loaded() }
            val key = homeModel()?.focus?.key
            val card = compose.onAllNodes(isFocused()).fetchSemanticsNodes().lastOrNull()?.boundsInRoot
            val screen = compose.onAllNodes(isRoot())[0].fetchSemanticsNode().boundsInRoot
            val wantedKey = "row:continue:${after.indexOf(expected)}:$expected"
            val stage = homeModel()?.hero?.value?.item?.id
            val ok = screens() == listOf(com.snacks.player.tv.ui.Screen.Home) && !focusInBar() && key == wantedKey && stage == expected &&
                focusLabel().startsWith("card Continue Watching") && card != null && card.left >= 0f && card.right <= screen.right
            val shown = homeModel()?.state?.value?.rows?.firstOrNull { it.kind == "continue" }?.items?.map { it.id }
            if (!ok) failed += "row $after at $frames: on ${focusedText()} [${focusLabel()}], key $key, stage $stage, card $card, Home shows $shown"
            leave()
        }
        assertTrue("focus lost its card when the row arrived:\n" + failed.joinToString("\n"), failed.isEmpty())
    }

    /**
     * An autoplay chain from the first Continue watching card: between two episodes the server's row is for a moment
     * without the show (another title first), then has it back with a later episode. Back: focus on the show's card, not
     * the title that stood in its place meanwhile.
     */
    @Test
    fun anAutoplayChainKeepsItsTitleThroughARowWithoutIt() {
        val library = AwkwardLibrary().apply { continueIds = listOf(25, 1, 2) }
        val (graph, _) = launch(Start.HOME, library)
        repeat(3) { if (!focusLabel().startsWith("card Continue Watching")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on the first card", focusLabel().startsWith("card Continue Watching #0 "))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        // Up Next taken: the first episode's end reported while the row lacks the show.
        library.continueIds = listOf(1, 2)
        playerModel()!!.let { compose.runOnUiThread { it.playNext(); graph.stateChanges.touch() } }
        loaded()
        assertTrue("the next episode plays (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Player)
        // The show back, a later episode of it first; Back during that episode.
        library.continueIds = listOf(24, 1, 2)
        compose.runOnUiThread { graph.stateChanges.touch() }
        loaded()
        back()
        compose.runOnUiThread { graph.stateChanges.touch() }
        repeat(3) { loaded() }
        assertEquals("Home", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
        assertEquals("on the show's card (${focusLabel()})", "row:continue:0:24", homeModel()?.focus?.key)
        assertEquals("the stage on it", 24, homeModel()?.hero?.value?.item?.id)
        assertTrue("not in the bar", !focusInBar())
    }

    @Test
    fun enteringARowLandsOnTheTitleLastCurrentThereWhereverItNowIs() {
        val library = AwkwardLibrary().apply { continueIds = listOf(1, 2, 3, 24, 25) }
        launch(Start.HOME, library)
        repeat(3) { if (!focusLabel().startsWith("card Continue Watching")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        // The third card (3), then up out of the row and back down: the row comes back to it.
        repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertTrue("on the third card (${focusLabel()})", homeModel()?.focus?.key == "row:continue:2:3")
        // A page over Home (Home built again), and the row reordered meanwhile: 3 moved one place along.
        library.continueIds = listOf(2, 1, 24, 3, 25)
        compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Settings) }
        loaded()
        compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.pop() }
        loaded()
        compose.runOnUiThread { homeModel()!!.load() }
        repeat(2) { loaded() }
        // Up into the stage, then Down into the row: its title, at its new place.
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        assertTrue("left the row (${focusLabel()})", !focusLabel().startsWith("card Continue Watching"))
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertEquals("on its title again, at its new place", "row:continue:3:3", homeModel()?.focus?.key)
    }

    /**
     * Home comes back with its rows: after a page (Back) and after a chain of episodes (Up Next taken, then the end), its
     * Continue watching row is drawn within the first frames, never a stage over empty rows while it reloads.
     */
    @Test
    fun homeComesBackWithItsRowsAtOnce() {
        val frames = ArrayList<String>()
        for (way in listOf("a page", "a chain of episodes")) {
            val library = AwkwardLibrary().apply { continueIds = listOf(25, 1, 2) }
            val (graph, _) = launch(Start.HOME, library)
            repeat(3) { if (!focusLabel().startsWith("card Continue Watching")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            if (way == "a page") {
                compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Detail(1)) }
                loaded()
                compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.pop() }
            } else {
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                loaded()
                playerModel()!!.let { compose.runOnUiThread { it.playNext(); graph.stateChanges.touch() } }
                loaded()
                library.continueIds = listOf(24, 1, 2)
                playerModel()!!.let { compose.runOnUiThread { it.skipCredits(); graph.stateChanges.touch() } }
            }
            var first = -1
            for (frame in 0 until 60) {
                settle(16)
                if (screens() == listOf(com.snacks.player.tv.ui.Screen.Home) &&
                    compose.onAllNodes(hasTestTag("home-rows"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty() &&
                    compose.onAllNodes(hasText("Continue Watching")).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
                ) {
                    first = frame
                    break
                }
            }
            frames += "$way: rows drawn at frame $first"
            assertTrue("$way: Home's rows drawn within its first frames ($first)", first in 0..6)
            leave()
        }
        println("Rows back:\n" + frames.joinToString("\n"))
    }

    /**
     * Home coming back (Back from a page, Back from Movies) shows in its first frame the rows on the screen, the current
     * one and the one peeking below it, and the rows off the screen only after it (one a frame), not all at once.
     */
    @Test
    fun homeComingBackShowsTheRowsOnTheScreenFirstAndTheRestAfter() {
        for (way in listOf("a page", "Movies")) {
            launch(Start.HOME)
            loaded()
            if (way == "a page") {
                repeat(3) { if (!focusLabel().startsWith("card Continue Watching")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Detail(1)) }
                loaded()
                compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.pop() }
            } else {
                toBar()
                repeat(6) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                loaded()
                toBar()
                assertEquals("on the Movies tab", "Movies", focusedText())
                back()
            }
            fun shows(text: String) = compose.onAllNodes(hasText(text), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
            var first = -1
            var rest = -1
            for (frame in 0 until 40) {
                settle(16)
                val home = screens() == listOf(com.snacks.player.tv.ui.Screen.Home) &&
                    compose.onAllNodes(hasTestTag("home-rows"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
                if (first < 0 && home && shows("Continue Watching")) {
                    first = frame
                    assertTrue("$way: the row peeking below comes in the same frame", shows("Just One"))
                    // (The third row's first card; Movies' grid, which has it too, has gone with the tab.)
                    assertTrue("$way: a row off the screen is not in that frame", !shows("Film 1000"))
                }
                if (first >= 0 && shows("Film 1000")) {
                    rest = frame
                    break
                }
            }
            assertTrue("$way: Home's rows on the screen drawn within its first frames ($first)", first in 0..6)
            assertTrue("$way: the rows off the screen follow ($rest, after $first)", rest > first)
            leave()
        }
    }

    /** The player on top's view model (null when no player is on top). */
    private fun playerModel(): com.snacks.player.tv.ui.player.PlayerViewModel? {
        val top = com.snacks.player.tv.ui.NavigatorProbe.current?.top ?: return null
        if (top.screen !is com.snacks.player.tv.ui.Screen.Player) return null
        val store = top.viewModelStore
        return store.keys().mapNotNull { store[it] as? com.snacks.player.tv.ui.player.PlayerViewModel }.firstOrNull()
    }

    /** Home's view model (the bottom of the stack). */
    private fun homeModel(): com.snacks.player.tv.ui.home.HomeViewModel? {
        val store = com.snacks.player.tv.ui.NavigatorProbe.current?.stack?.firstOrNull()?.viewModelStore ?: return null
        return store.keys().mapNotNull { store[it] as? com.snacks.player.tv.ui.home.HomeViewModel }.firstOrNull()
    }

    @Test
    fun takingTitlesOffMyListOnTheirPagesKeepsFocusInTheGridUntilItIsEmpty() {
        val library = AwkwardLibrary()
        launch(Start.HOME, library)
        toBar()
        repeat(6) { if (focusedText() != "My List") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        fun titleOf(label: String) = label.removePrefix("card ")
        // To the grid's first card.
        repeat(3) { key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
        assertTrue("in the grid (${focusedText()})", !focusInBar())
        val first = titleOf(focusLabel())
        // The focused card off My List on its page, then Back.
        fun takeOff() {
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertTrue("a title's page (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
            repeat(5) { if (focusLabel() != "My List") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            assertEquals("on My List", "My List", focusLabel())
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            back()
            loaded()
        }
        val order = library.myList.size
        assertEquals("three listed", 3, order)
        // The first card: focus to the card now in its place.
        val grid = listOf(first) + (1 until 3).map { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT); titleOf(focusLabel()) }
        repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
        assertEquals(first, titleOf(focusLabel()))
        takeOff()
        assertTrue("not in the bar (${focusedText()})", !focusInBar())
        assertEquals("the card now in its place", grid[1], titleOf(focusLabel()))
        // The last card: focus to the one before it.
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        assertEquals(grid[2], titleOf(focusLabel()))
        takeOff()
        assertTrue("not in the bar (${focusedText()})", !focusInBar())
        assertEquals("the card before it", grid[1], titleOf(focusLabel()))
        // The only card: the list is empty, focus to its tab.
        takeOff()
        assertTrue("My List is empty (${library.myList})", library.myList.isEmpty())
        assertTrue("in the bar", focusInBar())
        assertEquals("on the My List tab", "My List", focusedText())
    }

    /**
     * A card of the My List grid ([card]: its label; the second, the long title, unless said): its page, where it is marked
     * watched (Home asks for its grid again), and Back. The grid's answer is held until focus is back on the card;
     * [meanwhile] changes the list on the server first. Then the answer comes, and [then] checks. The grid as it is before
     * the answer (unless [library] lists more): Dune, the long title, Severance.
     */
    private fun gridAnswerAfterFocusCameBack(
        meanwhile: (AwkwardLibrary) -> Unit,
        library: AwkwardLibrary = AwkwardLibrary(),
        card: String = "card ${library.longTitle}",
        then: (library: AwkwardLibrary, server: FakeSnacks, release: () -> Unit) -> Unit,
    ) {
        val holding = java.util.concurrent.atomic.AtomicBoolean(false)
        val gate = java.util.concurrent.CountDownLatch(1)
        val (_, server) = launch(Start.HOME, library, server = { fake ->
            fake.media = { seen: FakeSnacks.Seen ->
                if (holding.get() && seen.path.contains("inMyList=true")) gate.await(10, java.util.concurrent.TimeUnit.SECONDS)
                library.answer(seen)
            }
        })
        toBar()
        repeat(6) { if (focusedText() != "My List") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        repeat(3) { key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
        repeat(5) { if (focusLabel() != card) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals(card, focusLabel())
        holding.set(true)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        meanwhile(library)
        repeat(5) { if (focusLabel() != "Mark watched" && focusLabel() != "Watched") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertTrue("on Watched (${focusLabel()})", focusLabel() == "Mark watched" || focusLabel() == "Watched")
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        // Back: focus comes back to the card, the grid still as it was.
        back()
        loaded()
        assertEquals("back on its card", card, focusLabel())
        then(library, server) {
            holding.set(false)
            gate.countDown()
        }
    }

    @Test
    fun aGridCardMovedAlongByAReloadAfterFocusCameBackKeepsFocus() {
        // Dune leaves My List elsewhere: the card with focus moves to the grid's first place, and focus stays on it.
        gridAnswerAfterFocusCameBack({ it.myList -= 1 }) { library, server, release ->
            release()
            loaded()
            quiet(server)
            settle(300)
            assertTrue("Dune left the grid", compose.onAllNodes(hasText("Dune: Part Two")).fetchSemanticsNodes().isEmpty())
            assertTrue("not in the bar (${focusedText()})", !focusInBar())
            assertEquals("still on its card", "card ${library.longTitle}", focusLabel())
            assertTrue("nothing left to come back to", homeModel()?.focus?.pending == false)
        }
    }

    @Test
    fun aGridCardWhoseTitleLeftInAReloadGivesFocusToTheCardInItsPlace() {
        // The long title leaves My List elsewhere (its page saw nothing of it): focus to the card now in its place.
        gridAnswerAfterFocusCameBack({ }) { library, server, release ->
            library.myList -= 2
            release()
            loaded()
            quiet(server)
            settle(300)
            assertTrue("the long title left the grid", compose.onAllNodes(hasText(library.longTitle)).fetchSemanticsNodes().isEmpty())
            assertTrue("not in the bar (${focusedText()})", !focusInBar())
            assertEquals("the card now in its place", "card Severance", focusLabel())
            assertTrue("nothing left to come back to", homeModel()?.focus?.pending == false)
        }
    }

    @Test
    fun aGridCardMovedOffTheScreenByAReloadIsBroughtOnWithFocus() {
        // Film 1100 listed after the three; 24 films come onto My List ahead of it elsewhere: four lines down, off the screen.
        val library = AwkwardLibrary().apply { myList += 1100 }
        gridAnswerAfterFocusCameBack({ it.myList += (1000..1023) }, library, "card Film 1100") { _, server, release ->
            release()
            loaded()
            quiet(server)
            settle(300)
            assertTrue("not in the bar (${focusedText()})", !focusInBar())
            assertEquals("on its card", "card Film 1100", focusLabel())
            assertTrue("its card on the screen", !offScreenFocus())
            assertTrue("nothing left to come back to", homeModel()?.focus?.pending == false)
            // A tab chosen now keeps focus on its tab.
            repeat(8) { if (!focusInBar()) key(AndroidKeyEvent.KEYCODE_DPAD_UP) }
            assertEquals("on its tab", "My List", focusedText())
            key(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertTrue("the tab chosen keeps focus (${focusedText()})", focusInBar())
        }
    }

    @Test
    fun aKeyAsAGridReloadMovesTheCardWithFocusWinsAndLeavesNothingBehind() {
        // Right as the grid's answer comes (before it is drawn, one frame after, two frames after): focus stays where
        // Right put it, and nothing is left to come back to: a tab chosen afterwards keeps focus on its tab.
        for (frames in 0..2) {
            gridAnswerAfterFocusCameBack({ it.myList -= 1 }) { _, server, release ->
                release()
                repeat(200) { if (homeModel()?.state?.value?.library?.any { it.id == 1 } != false) network() }
                assertTrue("the answer came ($frames frames)", homeModel()?.state?.value?.library?.none { it.id == 1 } == true)
                repeat(frames) { settle(16) }
                tap(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
                loaded()
                quiet(server)
                settle(300)
                assertTrue("not in the bar ($frames frames: ${focusedText()})", !focusInBar())
                assertEquals("where Right put it ($frames frames)", "card Severance", focusLabel())
                assertTrue("nothing left to come back to ($frames frames)", homeModel()?.focus?.pending == false)
                toBar()
                assertEquals("on its tab ($frames frames)", "My List", focusedText())
                key(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                loaded()
                assertTrue("the tab chosen keeps focus ($frames frames: ${focusedText()})", focusInBar())
            }
        }
    }

    @Test
    fun quickPressesOnMyListThenBackAtOnceLeaveFocusInTheGrid() {
        val library = AwkwardLibrary()
        val (_, server) = launch(Start.HOME, library)
        toBar()
        repeat(6) { if (focusedText() != "My List") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        fun titleOf(label: String) = label.removePrefix("card ")
        repeat(3) { key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
        val grid = listOf(titleOf(focusLabel())) + (1 until 3).map { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT); titleOf(focusLabel()) }
        // The second card's page; Select on My List, then twice more at once (off, on, off as pressed), and Back at once.
        key(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
        assertEquals(grid[1], titleOf(focusLabel()))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        val page = screens().last() as com.snacks.player.tv.ui.Screen.Detail
        repeat(5) { if (focusLabel() != "My List") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on My List", "My List", focusLabel())
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(50)
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(16)
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(50)
        back()
        repeat(15) { network(); settle(100) }
        quiet(server)
        settle(300)
        assertTrue("back on Home (${screens()})", screens().size == 1)
        assertTrue("not in the bar (${focusedText()})", !focusInBar())
        // Off the list: on the card now in its place (as with one slow press). Still on it: on a card of the grid.
        if (page.itemId !in library.myList) assertEquals(grid[2], titleOf(focusLabel()))
        else assertTrue("on a card of the grid (${focusLabel()})", titleOf(focusLabel()) in grid)
    }

    @Test
    fun backOnThePickerIsCancelAndNeverLeavesTheApp() {
        // Switching from Settings: Back does what Cancel does (back to Settings, on Switch profile).
        val (graph, _) = launch(Start.HOME, household = true) { runBlocking { it.auth.activate(1, null) } }
        compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Settings) }
        loaded()
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        repeat(3) { if (!focusedText().contains("Switch profile")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("the picker", graph.auth.state.value.active == null)
        back()
        loaded()
        assertTrue("the app stays", !compose.activity.isFinishing)
        assertEquals("Back is Cancel: Adult again", 1, graph.auth.state.value.active?.id)
        assertEquals("back on Settings", listOf(com.snacks.player.tv.ui.Screen.Home, com.snacks.player.tv.ui.Screen.Settings), screens())
        assertTrue("on Switch profile (${focusedText()})", focusedText().contains("Switch profile"))
        leave()
        // The picker with nothing to cancel (no profile chosen yet), then the Connect screen: Back asks "Exit Snacks?" (Home's
        // dialog, focus on its Cancel); Back again is that Cancel; the app stays.
        val (fresh, _) = launch(Start.HOME, household = true)
        assertTrue("the picker", fresh.auth.state.value.active == null)
        for (where in listOf("the picker", "the Connect screen")) {
            if (where == "the Connect screen") {
                compose.runOnUiThread { fresh.auth.forgetServer() }
                loaded()
            }
            fun dialog() = compose.onAllNodes(hasTestTag("exit-dialog"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
            assertTrue("$where: no dialog yet", !dialog())
            back()
            loaded()
            assertTrue("$where: Back asks to exit", dialog())
            assertEquals("$where: focus on its Cancel", "exit-cancel", focusedTag())
            back()
            loaded()
            assertTrue("$where: Back again cancels it", !dialog())
            assertTrue("$where: the app stays", !compose.activity.isFinishing)
        }
    }

    @Test
    fun settingsFocusGoesToEachSectionsFirstRowStaysInSettingsAndComesBackToTheRowItLeft() {
        val (_, _) = launch(Start.HOME)
        compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Settings) }
        loaded()
        val sections = listOf("Profile", "Playback", "Interface", "Server", "About")
        fun toSection(name: String) {
            repeat(6) {
                val at = sections.indexOf(focusLabel().removePrefix("nav "))
                if (at != sections.indexOf(name)) key(if (sections.indexOf(name) < at) AndroidKeyEvent.KEYCODE_DPAD_UP else AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            }
            assertEquals("on $name", "nav $name", focusLabel())
        }
        // Right from Server: its first row, Connected to (not Switch server, level with it).
        toSection("Server")
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        assertTrue("Server's first row (${focusedText()})", focusedText().contains("Connected to"))
        // Right on a row: it stays.
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        assertTrue("Right stays on the row (${focusedText()})", focusedText().contains("Connected to") && !focusInBar())
        // About has no rows: Right from it does nothing.
        key(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
        toSection("About")
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        assertEquals("Right from About goes nowhere", "nav About", focusLabel())
        // Playback: a row further down, up into the bar, and down again: the same row, the page where it was.
        toSection("Playback")
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        assertTrue("Playback's first row (${focusedText()})", focusedText().contains("Default quality"))
        repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        val row = focusedText()
        val at = compose.onAllNodes(isFocused()).fetchSemanticsNodes().last().boundsInRoot
        // (Back from a row: up to the bar, as the Back ladder has it.)
        back()
        loaded()
        assertTrue("in the bar", focusInBar())
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertEquals("back on the row it left", row, focusedText())
        assertEquals("the page where it was", at, compose.onAllNodes(isFocused()).fetchSemanticsNodes().last().boundsInRoot)
    }

    /**
     * Back twice at once from a Settings row's menu, at any gap: the first closes the menu, the second acts as a slow second
     * Back does from the row (up to the bar, as the Back ladder has it), wherever it lands as the menu closes: its release
     * at the menu's window easing out, its key-down there and its release once that window has gone, or the whole press at
     * the page before focus is back on the row, its release canceled at the page or lost with the menu's window too. A
     * single Back from the open menu only closes it, focus back on its row, Settings still up.
     */
    @Test
    fun backTwiceAtOnceFromASettingsMenuClosesItThenActsAsASlowBack() {
        fun menuUp() = windows().any { it.javaClass.name.endsWith("PopupLayout") }
        fun openDefaultQuality(): String {
            launch(Start.HOME)
            compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Settings) }
            loaded()
            // (Settings opens on Profile: Down to Playback, Right to its rows.)
            key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
            val row = focusedText()
            assertTrue("on Default quality ($row)", row.contains("Default quality"))
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            settle(600)
            assertTrue("its menu open", menuUp())
            return row
        }
        // One Back: the menu closes, focus back on its row; a slow Back from the row then goes up to the bar.
        val row = openDefaultQuality()
        back()
        loaded()
        assertTrue("one Back: the menu closed", !menuUp())
        assertEquals("one Back: focus back on its row", row, focusedText())
        assertEquals("one Back: Settings still up", com.snacks.player.tv.ui.Screen.Settings, screens().last())
        back()
        loaded()
        assertTrue("a slow Back from the row: up to the bar (${focusLabel()})", focusInBar())
        val slow = focusedText()
        // The menu open again (from the bar: Down, back on the row it left; anywhere else: Settings opened afresh).
        fun reopen() {
            if (screens().lastOrNull() == com.snacks.player.tv.ui.Screen.Settings && !menuUp()) {
                if (focusInBar()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
                if (focusedText() == row) {
                    key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                    settle(600)
                    if (menuUp()) return
                }
            }
            leave()
            openDefaultQuality()
        }
        // Back twice at once (QUICK_BACKS, each delivery): each ends as two slow Backs do, the menu closed, up to the bar,
        // Settings still up.
        twoBacksSwept("Settings menu", "${com.snacks.player.tv.ui.Screen.Settings}, bar, $slow", open = { reopen() }) {
            "${screens().lastOrNull()}, ${if (focusInBar()) "bar" else "page"}, ${focusedText()}"
        }
    }

    /**
     * Back twice at once from an episode row's menu on a show's page, at any gap: the first closes the menu, the second acts
     * as a slow second Back does from the row (the page before, once), wherever it lands as the menu closes, its release
     * canceled at the page or lost with the menu's window too. A single Back from the open menu only closes it, focus back
     * on its row.
     */
    @Test
    fun backTwiceAtOnceFromAnEpisodesMenuClosesItThenActsAsASlowBack() {
        fun menuUp() = windows().any { it.javaClass.name.endsWith("PopupLayout") }
        // (Continue watching kept as it is, so Home is the same each time the page is left.)
        launch(Start.SHOW, AwkwardLibrary().apply { continueIds = listOf(20, 1, 2) })
        // The show's page (again from Home: opened as a card opens it), its first episode's menu open.
        fun openEpisodeMenu(): String {
            if (screens().lastOrNull() !is com.snacks.player.tv.ui.Screen.Detail) {
                compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Detail(20)) }
                loaded()
            }
            repeat(8) { if (!focusLabel().startsWith("episode ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            assertEquals("on the first episode", "episode S1 · E1", focusLabel())
            val row = focusedText()
            hold(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 12)
            settle(600)
            assertTrue("its menu open", menuUp())
            return row
        }
        // One Back: the menu closes, focus back on its row; a slow Back from the row then goes to the page before.
        val row = openEpisodeMenu()
        back()
        loaded()
        assertTrue("one Back: the menu closed", !menuUp())
        assertEquals("one Back: focus back on its row", row, focusedText())
        back()
        loaded()
        assertTrue("a slow Back from the row: the page before (${screens()})", screens().none { it is com.snacks.player.tv.ui.Screen.Detail })
        // (Where two slow Backs end from a page opened from Home, as each below is.)
        openEpisodeMenu()
        back()
        loaded()
        back()
        loaded()
        val slow = landing()
        assertTrue("two slow Backs: on Home, focus on screen, nothing asked ($slow)", slow.screens == listOf(com.snacks.player.tv.ui.Screen.Home) && slow.onScreen && !slow.exitAsked)
        twoBacksSwept("An episode's menu", slow, open = {
            // (The page still up, a Back lost: it is left, and opened again from Home as each is.)
            if (screens().lastOrNull() is com.snacks.player.tv.ui.Screen.Detail) {
                compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.pop() }
                loaded()
            }
            openEpisodeMenu()
        }) { landing() }
    }

    /**
     * Back twice at once from a Continue watching card's quick menu on Home, at any gap: the first closes the menu, the
     * second acts as a slow second Back does from the card (up to the top: the Home tab), once, wherever it lands as the
     * menu closes, its release canceled at the page or lost with the menu's window too. A single Back from the open menu
     * only closes it, focus back on its card.
     */
    @Test
    fun backTwiceAtOnceFromAContinueCardsMenuClosesItThenActsAsASlowBack() {
        fun menuUp() = windows().any { it.javaClass.name.endsWith("PopupLayout") }
        val library = AwkwardLibrary().apply { continueIds = listOf(26, 1, 2) }
        launch(Start.HOME, library)
        val card = focusLabel()
        assertTrue("on Continue's first card ($card)", card.startsWith("card Continue Watching #0"))
        val cardText = focusedText()
        fun onCard() = focusedText() == cardText
        // Its quick menu open (from the top: down to the card again; anywhere else: Home launched afresh).
        fun openCardMenu() {
            if (focusInBar() && screens() == listOf(com.snacks.player.tv.ui.Screen.Home) && !menuUp()) repeat(4) { if (!onCard()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            if (!onCard() || menuUp() || screens() != listOf(com.snacks.player.tv.ui.Screen.Home)) {
                leave()
                launch(Start.HOME, library)
            }
            assertTrue("on Continue's first card (${focusLabel()})", onCard())
            hold(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 12)
            settle(600)
            assertTrue("its quick menu open", menuUp())
        }
        // One Back: the menu closes, focus back on its card; a slow Back from the card then goes up to the top.
        openCardMenu()
        back()
        loaded()
        assertTrue("one Back: the menu closed", !menuUp())
        assertTrue("one Back: focus back on its card (${focusedText()})", onCard())
        back()
        loaded()
        val slow = landing()
        assertTrue("two slow Backs: Home, up to the top, nothing asked ($slow)", slow.screens == listOf(com.snacks.player.tv.ui.Screen.Home) && slow.inBar && !slow.exitAsked)
        twoBacksSwept("A Continue card's menu", slow, open = { openCardMenu() }) { landing() }
    }

    /** The season labels the page offers as buttons outside a menu: its tabs, or its season select's one. */
    private fun seasonButtons(): List<String> =
        compose.onAllNodes(hasClickAction() and !hasAnyAncestor(isPopup())).fetchSemanticsNodes(atLeastOneRootRequired = false)
            .mapNotNull { node -> node.config.getOrNull(SemanticsProperties.Text)?.joinToString { it.text } }
            .filter { it == "Specials" || it.matches(Regex("Season \\d+")) }

    /** A show's page, opened from Home. */
    private fun showPage(id: Int) {
        compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Detail(id)) }
        loaded()
    }

    /**
     * A show's season tabs give way to one season select ("Season N", opening the seasons' menu) only where they do not fit
     * beside Mark season watched, at each text size: The Long Run (Specials and 25 seasons) has the select at Small,
     * Medium and Large; Four Seasons keeps its four tabs at each.
     */
    @Test
    fun theSeasonTabsGiveWayToASeasonSelectOnlyWhereTheyDoNotFit() {
        for (size in listOf("small", "medium", "large")) {
            launch(Start.HOME, prepare = { graph -> graph.updateSettings { it.copy(textSize = size) } })
            showPage(600)
            assertEquals("$size, The Long Run: one select, Season 1", listOf("Season 1"), seasonButtons())
            leave()
            launch(Start.HOME, prepare = { graph -> graph.updateSettings { it.copy(textSize = size) } })
            showPage(700)
            assertEquals("$size, Four Seasons: its tabs", (1..4).map { "Season $it" }, seasonButtons())
            leave()
        }
    }

    /**
     * A show with more seasons than tabs fit chooses its season from a menu: Down from the page's buttons lands on the season
     * select; one Back from its open menu only closes it, focus back on the select; Season 25 chosen from the menu shows its
     * episodes, the select reading it, focus back on it; Mark season watched marks Season 25; Back from the page leaves it.
     */
    @Test
    fun aShowWithMoreSeasonsThanFitChoosesItsSeasonFromAMenu() {
        fun menuUp() = windows().any { it.javaClass.name.endsWith("PopupLayout") }
        fun shown(text: String) = compose.onAllNodes(hasText(text), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        val library = AwkwardLibrary()
        launch(Start.HOME, library)
        showPage(600)
        repeat(5) { if (!focusLabel().startsWith("season ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("Down to the season select", "season select Season 1", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
        assertTrue("its menu open", menuUp())
        assertEquals("on the selected season", "menu Season 1", focusLabel())
        back()
        loaded()
        assertTrue("one Back: the menu closed", !menuUp())
        assertEquals("one Back: focus on the select", "Season 1", focusedText())
        assertTrue("one Back: the page still up", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
        repeat(30) { if (focusLabel() != "menu Season 25") key(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 200) }
        assertEquals("down the menu to Season 25", "menu Season 25", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("the menu closed", !menuUp())
        assertEquals("Season 25 chosen", "Season 25", selectedSeasonLabel())
        assertEquals("the select reads it", listOf("Season 25"), seasonButtons())
        assertTrue("its episodes", shown("Long Run 25x1") && !shown("Long Run 1x1"))
        assertEquals("focus back on the select", "Season 25", focusedText())
        repeat(3) { if (!focusedText().contains("Mark season watched")) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertTrue("on Mark season watched (${focusedText()})", focusedText().contains("Mark season watched"))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("Season 25 marked watched on the server (${library.watched})", 626 in library.watched && 602 !in library.watched)
        back()
        loaded()
        assertEquals("Back from the page: Home", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
    }

    /**
     * Details on an episode of a long run (the stage's, or a Continue watching card's Go to details) opens its show's page
     * with that episode's season chosen (the season select reading it) and focus on the episode; Up from its season's first
     * episode goes to the select; Back returns to Home where Details was chosen.
     */
    @Test
    fun detailsOnAnEpisodeOfALongRunOpensItsSeasonInTheSeasonSelect() {
        val landed = com.snacks.player.tv.ui.Screen.Detail(600, com.snacks.player.tv.ui.EpisodeLanding(12_003, 20, 621))
        fun onItsSeason(how: String) {
            assertEquals("$how: the show's page", landed, screens().last())
            assertEquals("$how: Season 20 chosen", "Season 20", selectedSeasonLabel())
            assertEquals("$how: the select reads it", listOf("Season 20"), seasonButtons())
            assertEquals("$how: focus on the episode", "episode S20 · E3", focusLabel())
            key(AndroidKeyEvent.KEYCODE_DPAD_UP)
            key(AndroidKeyEvent.KEYCODE_DPAD_UP)
            assertEquals("$how: Up to its season's first episode", "episode S20 · E1", focusLabel())
            key(AndroidKeyEvent.KEYCODE_DPAD_UP)
            assertEquals("$how: Up from it, the season select", "season select Season 20", focusLabel())
            back()
            loaded()
            assertEquals("$how: Back, Home", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
        }
        // The stage's Details.
        launch(Start.HOME, AwkwardLibrary().apply { continueIds = listOf(12_003, 1, 2) })
        assertTrue("the stage shows the episode", homeModel()?.hero?.value?.item?.id == 12_003)
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        repeat(3) { if (focusedText() != "Details") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on the stage's Details", "Details", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        onItsSeason("the stage's Details")
        assertEquals("Back: on the stage's Details", "Details", focusedText())
        leave()
        // Continue watching's Go to details.
        launch(Start.HOME, AwkwardLibrary().apply { continueIds = listOf(12_003, 1, 2) })
        val card = focusLabel()
        assertTrue("on Continue's first card ($card)", card.startsWith("card Continue Watching #0"))
        hold(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 12)
        settle(600)
        repeat(3) { if (focusLabel() != "menu Go to details") key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("on Go to details", "menu Go to details", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        onItsSeason("Go to details")
        assertEquals("Back: on its card", card, focusLabel())
    }

    /**
     * Back twice at once from the season select's open menu ends as two slow Backs do (the menu closed, then the page left:
     * Home), at gaps across the menu's close, its second release plain, canceled at the page, or lost with the menu's window.
     */
    @Test
    fun backTwiceAtOnceFromTheSeasonMenuEndsAsTwoSlowBacks() {
        fun menuUp() = windows().any { it.javaClass.name.endsWith("PopupLayout") }
        launch(Start.HOME, AwkwardLibrary())
        fun openMenu() {
            if (screens().lastOrNull() !is com.snacks.player.tv.ui.Screen.Detail) showPage(600)
            repeat(5) { if (!focusLabel().startsWith("season ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            assertEquals("on the season select", "season select Season 1", focusLabel())
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
            assertTrue("its menu open", menuUp())
        }
        openMenu()
        back()
        loaded()
        back()
        loaded()
        val slow = landing()
        assertEquals("two slow Backs: Home", listOf(com.snacks.player.tv.ui.Screen.Home), slow.screens)
        val missed = ArrayList<String>()
        val timings = listOf(Triple(40L, 40L, 40L), Triple(40L, 100L, 40L), Triple(6L, 136L, 81L), Triple(40L, 180L, 40L), Triple(40L, 260L, 40L), Triple(40L, 400L, 40L))
        for (delivery in Delivery.values()) for ((hold1, gap, hold2) in timings) {
            // (A Back lost: the page still up; it is left, and opened again from Home as each is.)
            if (screens().lastOrNull() is com.snacks.player.tv.ui.Screen.Detail) {
                compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.pop() }
                loaded()
            }
            openMenu()
            val way = twoBacks(hold1, gap, hold2, delivery)
            loaded()
            val ended = landing()
            if (menuUp() || ended != slow) missed += "${delivery.name.lowercase()} $hold1/$gap/$hold2 ms ($way): $ended"
        }
        assertTrue("each as two slow Backs end ($slow): ${missed.size} not: $missed", missed.isEmpty())
    }

    /**
     * Episode numbers of a hundred and more stay on one line beside their titles, at each text size: The Long Season's
     * E99, E100 and E150 (the page landed on each), each number as tall as one line of its style, and the title after it.
     */
    @Test
    fun episodeNumbersOfAHundredAndMoreStayOnOneLine() {
        for (size in listOf("small", "medium", "large")) {
            launch(Start.HOME, prepare = { graph -> graph.updateSettings { it.copy(textSize = size) } })
            var oneLine = 0f
            for (number in listOf(1, 99, 100, 150)) {
                compose.runOnUiThread {
                    com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Detail(800, com.snacks.player.tv.ui.EpisodeLanding(14_000 + number, 1, 801)))
                }
                loaded()
                assertEquals("$size: on E$number", "episode S1 · E$number", focusLabel())
                val shown = compose.onAllNodes(hasText("$number"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false)
                    .firstOrNull { it.layoutInfo.isPlaced && it.boundsInRoot.height > 0f }
                assertTrue("$size: E$number's number shown", shown != null)
                val title = compose.onAllNodes(hasText("Long Season $number"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).first().boundsInRoot
                val place = shown!!.boundsInRoot
                if (number == 1) oneLine = place.height
                assertEquals("$size: E$number's number on one line ($place)", oneLine, place.height, 0.5f)
                assertTrue("$size: E$number's title after its number ($place, $title)", title.left >= place.right)
                compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.pop() }
                loaded()
            }
            leave()
        }
    }

    /**
     * Home coming back to a grid's deep line (the account menu, Switch profile and the picker's Cancel, the Movies grid
     * held down some 300 lines) asks for the titles down to it in pages of 200, a few at once, and puts them in the grid in
     * one change: from its first page to past the line in a single step, the grid back where it was, focus on the avatar.
     * A sort chosen while those titles come cancels them: the grid is the new sort's first page, none of them in it.
     */
    @Test
    fun aGridsDeepLineComesBackInOneGo() {
        val library = AwkwardLibrary().apply { addedFilms = 2400 }
        val (graph, fake) = launch(Start.HOME, library, household = true) { runBlocking { it.auth.activate(1, null) } }
        loaded()
        toBar()
        repeat(5) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        repeat(4) { if (!onGridCard()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        hold(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 330)
        loaded()
        val deep = gridIndex()
        assertTrue("down the grid ($deep)", deep / 6 >= 250)
        // The account menu from where the grid is (focus asked for on the avatar: no key takes the grid back to its top).
        fun pickerFromHere() {
            val bar = compose.onAllNodes(hasClickAction() and hasAnyAncestor(hasTestTag("top-bar")), useUnmergedTree = true)
            bar[bar.fetchSemanticsNodes().withIndex().maxByOrNull { it.value.boundsInRoot.right }!!.index].requestFocus()
            settle(400)
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
            repeat(4) { if (!focusedText().contains("Switch profile")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertTrue("the picker", graph.auth.state.value.active == null)
            compose.onNode(hasText("Cancel") and hasClickAction()).requestFocus()
            settle(300)
        }
        fun takes(from: Int) = fake.requests("/api/media/v1/items").drop(from).filter { it.path.contains("type=movie") }
            .mapNotNull { Regex("take=(\\d+)").find(it.path)?.groupValues?.get(1)?.toInt() }
        pickerFromHere()
        val asked = fake.requests("/api/media/v1/items").size
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 0)
        val sizes = ArrayList<Int>()
        repeat(60) {
            network()
            settle(50)
            homeModel()?.state?.value?.library?.size?.let { if (sizes.lastOrNull() != it) sizes += it }
        }
        loaded()
        assertEquals("Adult again", 1, graph.auth.state.value.active?.id)
        val pages = takes(asked)
        assertEquals("its first page, then pages of 200 ($pages)", listOf(120) + List(pages.size - 1) { 200 }, pages)
        // (The grid asked again: none, then its first page, then past the line.)
        val first = sizes.indexOfFirst { it in 1..120 }
        assertTrue("from its first page to past the line in one change ($sizes)", first >= 0 && sizes.getOrNull(first + 1)?.let { it > deep } == true)
        assertTrue("focus on the avatar (${focusLabel()})", onAvatar())
        assertTrue("the grid back at its line", compose.onAllNodes(hasText("Film ${1200 + deep}", substring = true), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
        // Again, a sort chosen while the titles come (the grid's later pages held on the server): they are not put in.
        pickerFromHere()
        library.laterPagesHeld = true
        val laterBefore = library.laterPageAsks.get()
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 0)
        var rounds = 0
        while (rounds++ < 80 && (library.laterPageAsks.get() == laterBefore || homeModel() == null)) {
            network()
            settle(50)
        }
        compose.runOnUiThread { homeModel()!!.applyFilters(com.snacks.player.tv.data.LibraryFilters(sort = "added")) }
        settle(200)
        library.laterPagesHeld = false
        repeat(2) { loaded() }
        val now = homeModel()!!.state.value
        assertEquals("the new sort's", "added", now.filters.sort)
        assertEquals("its first page only", 120, now.library.size)
    }

    /** The Movies tab's grid (its first page in), from wherever focus is on Home. */
    private fun moviesTab() {
        toBar()
        repeat(5) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
    }

    /** Whether the A-Z chip is on the filter bar. */
    private fun jumpChipShown() = compose.onAllNodes(hasText("A\u2013Z") and hasClickAction() and hasAnyAncestor(hasTestTag("page-chips")))
        .fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()

    /**
     * Focus on the A-Z chip, as a viewer goes there: from the grid, Back (the grid to its top, focus on its tab); Down to
     * the chips; along them to it.
     */
    private fun toJumpChip() {
        if (!focusInBar() && !onChips()) {
            back()
            loaded()
        }
        repeat(3) { if (!onChips()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        repeat(6) { if (onChips() && focusedText() != "A\u2013Z") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on the A-Z chip", "A\u2013Z", focusedText())
    }

    /** The A-Z chip's menu open, from wherever focus is on the grid's page. */
    private fun openJumpMenu() {
        toJumpChip()
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
        assertTrue("the Jump to menu open", windows().any { it.javaClass.name.endsWith("PopupLayout") })
    }

    /** In the open Jump to menu, Up or Down to [letter]. */
    private fun toLetter(letter: String) {
        val order = listOf("#") + ('A'..'Z').map { it.toString() }
        repeat(30) {
            val now = focusLabel().removePrefix("menu ")
            if (now != letter) key(if (order.indexOf(now) > order.indexOf(letter)) AndroidKeyEvent.KEYCODE_DPAD_UP else AndroidKeyEvent.KEYCODE_DPAD_DOWN, 160)
        }
        assertEquals("on $letter in the menu", "menu $letter", focusLabel())
    }

    /**
     * The A-Z chip on a title-sorted grid (Movies: 2,600 films over # and A to Z, Q and X with none). Its menu opens on the
     * letter at the grid's top, the letters with no titles passed over. A far letter (W) fills the grid down to its first
     * title in pages of 200, in one change, the chip still reading "A-Z" while they come (its chevron turning), then focus
     * is on that title. The menu then opens on W (the last card focused); a near letter (B, its titles in) asks for nothing
     * and puts focus on its first title; so does a letter whose first title is on the screen (#, the grid at its top).
     */
    @Test
    fun theAToZChipTakesFocusToALettersFirstTitle() {
        val library = AwkwardLibrary().apply { spreadFilms = 2600 }
        val (_, fake) = launch(Start.HOME, library)
        loaded()
        moviesTab()
        val letters = library.movieLetters()
        fun first(letter: String) = letters.first { it.first == letter }.second
        assertTrue("the chip on the bar", jumpChipShown())
        openJumpMenu()
        assertEquals("opened on the grid's top letter", "menu #", focusLabel())
        val passed = ArrayList<String>()
        repeat(30) {
            if (focusLabel() != "menu W") {
                key(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 160)
                passed += focusLabel()
            }
        }
        assertEquals("on W", "menu W", focusLabel())
        assertTrue("Q and X passed over ($passed)", "menu Q" !in passed && "menu X" !in passed && "menu P" in passed && "menu R" in passed)
        fun takes(from: Int) = fake.requests("/api/media/v1/items").drop(from).filter { it.path.contains("type=movie") }
            .mapNotNull { Regex("take=(\\d+)").find(it.path)?.groupValues?.get(1)?.toInt() }
        val asked = fake.requests("/api/media/v1/items").size
        val w = first("W")
        library.laterPagesHeld = true
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 0)
        settle(300)
        assertEquals("W's titles on their way", "W", homeModel()!!.state.value.jumping)
        assertTrue("the chip still reads A-Z", jumpChipShown())
        val sizes = arrayListOf(homeModel()!!.state.value.library.size)
        library.laterPagesHeld = false
        var rounds = 0
        while (rounds++ < 80 && focusLabel() != "card ${library.spreadTitle(w)}") {
            network()
            settle(50)
            homeModel()!!.state.value.library.size.let { if (sizes.last() != it) sizes += it }
        }
        loaded()
        assertEquals("focus on W's first title", "card ${library.spreadTitle(w)}", focusLabel())
        val pages = takes(asked)
        assertEquals("pages of 200 ($pages)", List((w + 1 - 120 + 199) / 200) { 200 }, pages)
        assertTrue("from the first page to past W in one change ($sizes)", sizes.size == 2 && sizes[0] == 120 && sizes[1] > w)
        assertEquals("the chevron back", null, homeModel()!!.state.value.jumping)
        // The menu again (Back first: the grid to its top): opened on W, the last card focused.
        openJumpMenu()
        assertEquals("opened on the last card's letter", "menu W", focusLabel())
        toLetter("B")
        val before = fake.requests("/api/media/v1/items").size
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertEquals("B's first title", "card ${library.spreadTitle(first("B"))}", focusLabel())
        assertEquals("nothing asked for B", before, fake.requests("/api/media/v1/items").size)
        // A letter whose first title is on the screen: # (Back: the grid at its top).
        openJumpMenu()
        assertEquals("opened on B", "menu B", focusLabel())
        toLetter("#")
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertEquals("the first title", "card ${library.spreadTitle(0)}", focusLabel())
    }

    /**
     * A key pressed while a far letter's titles come keeps focus where the viewer put it: the titles still come into the
     * grid and the chip's chevron is back, focus not taken to the letter. A page that fails ends a jump at once: the
     * chevron back, the grid's error, nothing put in, focus still on the chip.
     */
    @Test
    fun aKeyWhileAJumpsTitlesComeKeepsFocusAndAFailedPageEndsTheJump() {
        val library = AwkwardLibrary().apply { spreadFilms = 2600 }
        launch(Start.HOME, library)
        loaded()
        moviesTab()
        val w = library.movieLetters().first { it.first == "W" }.second
        openJumpMenu()
        toLetter("W")
        library.laterPagesHeld = true
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 0)
        settle(300)
        assertEquals("W's titles on their way", "W", homeModel()!!.state.value.jumping)
        assertEquals("focus on the chip meanwhile", "A\u2013Z", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        val went = focusLabel()
        assertTrue("Down: into the grid's first line ($went, ${gridIndex()})", onGridCard() && gridIndex() in 0 until 6)
        library.laterPagesHeld = false
        repeat(2) { loaded() }
        val came = homeModel()!!.state.value
        assertTrue("the titles came (${came.library.size})", came.library.size > w)
        assertEquals("the chevron back", null, came.jumping)
        assertEquals("focus where the viewer put it", went, focusLabel())
        // A page that fails (Z, past the titles in).
        val z = library.movieLetters().first { it.first == "Z" }.second
        assertTrue("Z's titles not in yet", came.library.size <= z)
        library.laterPagesFail = true
        openJumpMenu()
        toLetter("Z")
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 0)
        repeat(10) {
            network()
            settle(50)
        }
        val failed = homeModel()!!.state.value
        assertEquals("the chevron back at once", null, failed.jumping)
        assertTrue("the grid's error", failed.error != null)
        assertEquals("nothing put in", came.library.size, failed.library.size)
        assertEquals("focus still on the chip", "A\u2013Z", focusedText())
        library.laterPagesFail = false
    }

    /**
     * The A-Z chip only on a title-sorted Movies or TV Shows grid of 40 titles or more whose letters the server gives:
     * none with another sort, under 40 titles (a filter), or where the server gives no letters; back with Title A to Z.
     */
    @Test
    fun theAToZChipOnlyOnATitleSortedGridOfFortyTitlesOrMore() {
        val library = AwkwardLibrary().apply { filteredMovies = 10 }
        launch(Start.HOME, library)
        loaded()
        moviesTab()
        assertTrue("Movies by title: the chip", jumpChipShown())
        fun filters(next: com.snacks.player.tv.data.LibraryFilters) {
            compose.runOnUiThread { homeModel()!!.applyFilters(next) }
            loaded()
        }
        filters(com.snacks.player.tv.data.LibraryFilters(sort = "added"))
        assertTrue("Recently added: no chip", !jumpChipShown())
        filters(com.snacks.player.tv.data.LibraryFilters(sort = "title"))
        assertTrue("Title A to Z again: the chip", jumpChipShown())
        filters(com.snacks.player.tv.data.LibraryFilters(sort = "title", genre = "Drama"))
        assertEquals("a genre of 10 titles", 10, homeModel()!!.state.value.libraryTotal)
        assertTrue("10 titles: no chip", !jumpChipShown())
        filters(com.snacks.player.tv.data.LibraryFilters(sort = "title"))
        assertTrue("all titles again: the chip", jumpChipShown())
        library.letterIndex = false
        filters(com.snacks.player.tv.data.LibraryFilters(sort = "year"))
        filters(com.snacks.player.tv.data.LibraryFilters(sort = "title"))
        assertTrue("no letters from the server: no chip", !jumpChipShown())
        library.letterIndex = true
        toBar()
        repeat(5) { if (focusedText() != "TV Shows") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("TV Shows by title: the chip", jumpChipShown())
    }

    /**
     * The A-Z chip gives way where the filter bar has no room for it, so the bar never slides for it: at each text size,
     * Movies by title, then with a genre chosen (Clear on the bar too, 44 titles): every chip whole within the bar's region,
     * the A-Z chip there at Small and Medium both times, and at Large with no filter, but not at Large with the genre.
     */
    @Test
    fun theAToZChipGivesWayWhereTheBarHasNoRoomForIt() {
        val shown = ArrayList<String>()
        for (size in listOf("small", "medium", "large")) {
            launch(Start.HOME, prepare = { graph -> graph.updateSettings { it.copy(textSize = size) } })
            loaded()
            moviesTab()
            for (genre in listOf(null, "Drama")) {
                if (genre != null) {
                    compose.runOnUiThread { homeModel()!!.applyFilters(com.snacks.player.tv.data.LibraryFilters(sort = "title", genre = genre)) }
                    loaded()
                }
                val bar = compose.onAllNodes(hasTestTag("page-chips")).fetchSemanticsNodes(atLeastOneRootRequired = false).single().boundsInRoot
                val end = bar.right - with(compose.density) { androidx.compose.ui.unit.Dp(48f).toPx() }
                val chips = compose.onAllNodes(hasClickAction() and hasAnyAncestor(hasTestTag("page-chips"))).fetchSemanticsNodes(atLeastOneRootRequired = false)
                val whole = chips.all { it.boundsInRoot.left >= bar.left - 0.5f && it.boundsInRoot.right <= end + 0.5f }
                assertTrue("$size, ${genre ?: "no filter"}: every chip whole in the bar (${chips.map { it.boundsInRoot.left.toInt()..it.boundsInRoot.right.toInt() }}, bar to ${end.toInt()})", whole)
                if (jumpChipShown()) shown += "$size ${genre ?: "all"}"
            }
        }
        assertEquals("the A-Z chip where it has room", listOf("small all", "small Drama", "medium all", "medium Drama", "large all"), shown)
    }

    /**
     * Back from the A-Z chip's open menu closes it, focus back on the chip, and a Back then goes up to the bar (the grid's
     * tab). Twice at once (QUICK_BACKS, each delivery) ends as those two slow Backs do, Home still the screen.
     */
    @Test
    fun backFromTheAToZMenuClosesItAndTwiceAtOnceEndsAsTwoSlowBacks() {
        fun menuUp() = windows().any { it.javaClass.name.endsWith("PopupLayout") }
        launch(Start.HOME, AwkwardLibrary())
        loaded()
        moviesTab()
        openJumpMenu()
        back()
        loaded()
        assertTrue("one Back: the menu closed", !menuUp())
        assertEquals("focus back on the chip", "A\u2013Z", focusedText())
        back()
        loaded()
        fun ended() = "${screens().lastOrNull()}, ${if (focusInBar()) "bar" else "page"}, ${focusedText()}"
        val slow = ended()
        assertEquals("a Back then: up to the bar, on Movies", "${com.snacks.player.tv.ui.Screen.Home}, bar, Movies", slow)
        twoBacksSwept("A-Z menu", slow, open = { openJumpMenu() }) { ended() }
    }

    /**
     * A quick double Select on a Settings row with choices (Audio language) never steps its value: the first opens its
     * menu (the current choice checked and focused), the second, at once, picks that same choice, which changes nothing
     * and saves nothing. A choice made in the menu then is saved, shown on the row, and focus is back on the row.
     */
    @Test
    fun aQuickDoublePressOnASettingsRowOpensItsMenuAndChangesNothing() {
        val library = AwkwardLibrary()
        launch(Start.HOME, library)
        compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Settings) }
        loaded()
        // (Settings opens on Profile: Down to Playback, Right to its rows.)
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        repeat(4) { if (!focusedText().contains("Audio language")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on Audio language (${focusedText()})", focusedText().contains("Audio language"))
        val was = library.preferences
        // Two presses 50 ms apart.
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(34)
        tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertEquals("nothing saved (${library.preferences})", was, library.preferences)
        fun inMenu() = compose.onAllNodes(isFocused() and hasAnyAncestor(isPopup()), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        if (!inMenu()) {
            assertTrue("back on the row (${focusedText()})", focusedText().contains("Audio language") && focusedText().contains("Original language"))
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
        }
        assertTrue("its menu open", inMenu())
        assertEquals("on the current choice", "menu Original language", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertEquals("on English", "menu English", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("English saved (${library.preferences})", library.preferences.contains("\"audioLanguage\":\"eng\""))
        assertTrue("the menu closed, focus on the row showing it (${focusedText()})", !inMenu() && focusedText().contains("Audio language") && focusedText().contains("English"))
    }

    /** The title page on top (its model), if any. */
    private fun titlePage(): com.snacks.player.tv.ui.detail.DetailViewModel? {
        val store = com.snacks.player.tv.ui.NavigatorProbe.current?.top?.viewModelStore ?: return null
        return store.keys().mapNotNull { store[it] as? com.snacks.player.tv.ui.detail.DetailViewModel }.firstOrNull()
    }

    /**
     * [presses] fast presses ([gapMs] apart) of a toggle that writes to the server ([write]: its path), the first write
     * answered late, so writes sent at once would reach the server before it; or ([answerAfter]) answered after that many
     * presses, its answer in before the next. [find] puts focus on the toggle on [start]'s screen. [backAtOnce]: Back at
     * once after the presses. [failSecond]: the server refuses the second write. Answers the library and the methods and
     * bodies of the writes as the server received them, in order.
     */
    private fun fastPresses(
        start: Start, presses: Int, write: Regex, find: () -> Unit,
        backAtOnce: Boolean = false, failSecond: Boolean = false, library: AwkwardLibrary = AwkwardLibrary(),
        gapMs: Long? = null, answerAfter: Int? = null,
    ): Pair<AwkwardLibrary, List<String>> {
        val first = java.util.concurrent.atomic.AtomicBoolean(true)
        val count = java.util.concurrent.atomic.AtomicInteger()
        val gate = java.util.concurrent.CountDownLatch(1)
        val firstAnswered = java.util.concurrent.atomic.AtomicBoolean(false)
        val writes = java.util.concurrent.CopyOnWriteArrayList<String>()
        val (_, server) = launch(start, library, server = { fake ->
            fake.media = { seen: FakeSnacks.Seen ->
                if (seen.method != "GET" && write.containsMatchIn(seen.path.substringBefore('?'))) {
                    writes += "${seen.method} ${seen.body}"
                    val n = count.incrementAndGet()
                    val late = first.getAndSet(false)
                    if (late) gate.await(10, java.util.concurrent.TimeUnit.SECONDS)
                    val answer = if (failSecond && n == 2) FakeSnacks.json(500, """{"error":"server_error","message":"Something broke."}""") else library.answer(seen)
                    if (late) firstAnswered.set(true)
                    answer
                } else library.answer(seen)
            }
        })
        loaded()
        find()
        val wasKeyMs = keyMs
        // (Presses [gapMs] apart, each held for half of that at most.)
        if (gapMs != null) keyMs = minOf(keyMs, maxOf(4L, gapMs / 2))
        try {
            repeat(presses) { press ->
                tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                if (press + 1 == answerAfter) {
                    // The first write answered now: its answer in (and shown) before the next press.
                    gate.countDown()
                    repeat(200) { if (!firstAnswered.get()) network() }
                    repeat(10) { network(); settle(16) }
                }
                settle(if (gapMs != null) maxOf(0L, gapMs - keyMs) else 50L)
            }
        } finally {
            keyMs = wasKeyMs
        }
        if (backAtOnce) back()
        settle(100)
        gate.countDown()
        repeat(3) { loaded() }
        quiet(server)
        return library to writes.toList()
    }

    /** Each write asks for the opposite of the one before it (as pressed), and there is one a press. */
    private fun assertAlternate(what: String, presses: Int, writes: List<String>) {
        assertEquals("$what: a write a press ($writes)", presses, writes.size)
        assertTrue("$what: each write the opposite of the one before ($writes)", writes.zipWithNext().all { (a, b) -> a != b })
    }

    private fun toMyList() {
        repeat(5) { if (focusLabel() != "My List") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on My List", "My List", focusLabel())
    }

    private fun toWatched() {
        repeat(5) { if (focusLabel() != "Mark watched" && focusLabel() != "Watched") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertTrue("on Watched (${focusLabel()})", focusLabel() == "Mark watched" || focusLabel() == "Watched")
    }

    @Test
    fun fastPressesOnATitlesMyListEndAsTheirCount() {
        // Dune is on My List: an odd count of presses takes it off, an even one leaves it on; with Back at once after them too.
        for (backAtOnce in listOf(false, true)) for (presses in 1..4) {
            val what = "$presses presses${if (backAtOnce) ", Back at once" else ""}"
            val (library, writes) = fastPresses(Start.FILM, presses, Regex("items/1/state$"), ::toMyList, backAtOnce)
            assertAlternate(what, presses, writes)
            assertEquals("$what: on My List", presses % 2 == 0, 1 in library.myList)
            if (!backAtOnce) assertEquals("$what: the page shows the server's state", 1 in library.myList, titlePage()?.state?.value?.item?.userState?.inMyList)
            leave()
        }
    }

    @Test
    fun fastPressesOnATitlesWatchedEndAsTheirCount() {
        for (presses in 1..4) {
            val (library, writes) = fastPresses(Start.FILM, presses, Regex("items/1/watched$"), ::toWatched)
            assertAlternate("$presses presses", presses, writes)
            assertEquals("$presses presses: watched", presses % 2 == 1, 1 in library.watched)
            assertEquals("$presses presses: the page shows the server's state", 1 in library.watched, titlePage()?.state?.value?.item?.userState?.completed)
            leave()
        }
    }

    @Test
    fun fastPressesOnAShowsMyListWatchedAndSeasonEndAsTheirCount() {
        for (presses in listOf(2, 3)) {
            val (listed, listWrites) = fastPresses(Start.SHOW, presses, Regex("items/20/state$"), ::toMyList)
            assertAlternate("the show's My List, $presses presses", presses, listWrites)
            assertEquals("the show's My List, $presses presses", presses % 2 == 0, 20 in listed.myList)
            leave()
            val (seen, watchWrites) = fastPresses(Start.SHOW, presses, Regex("items/20/watched$"), ::toWatched)
            assertAlternate("the show's Watched, $presses presses", presses, watchWrites)
            assertEquals("the show's Watched, $presses presses", watchWrites.last().startsWith("POST"), 20 in seen.watched)
            leave()
            val (season, seasonWrites) = fastPresses(Start.SHOW, presses, Regex("items/21/watched$"), {
                compose.onAllNodes(hasText("season watched", substring = true) and hasClickAction()).onFirst().requestFocus()
                settle(300)
                assertTrue("on Mark season watched (${focusedText()})", focusedText().contains("season watched"))
            })
            assertAlternate("the season's Watched, $presses presses", presses, seasonWrites)
            assertEquals("the season's Watched, $presses presses", seasonWrites.last().startsWith("POST"), 21 in season.watched)
            leave()
        }
    }

    /**
     * Watched (a film's, a show's, a season's) in bursts: three presses 14 or 100 ms apart, the first write's answer late
     * (after them all) or landing between presses (after the first, after the second). Every press counts: a write a press,
     * each the opposite of the one before (the next press works from the answer shown), the end the count's.
     */
    @Test
    fun watchedPressesInBurstsAllCountWhenAnAnswerLandsBetweenThem() {
        val season = {
            compose.onAllNodes(hasText("season watched", substring = true) and hasClickAction()).onFirst().requestFocus()
            settle(300)
            assertTrue("on Mark season watched (${focusedText()})", focusedText().contains("season watched"))
        }
        val places = listOf(Triple("the film's", Start.FILM, 1), Triple("the show's", Start.SHOW, 20), Triple("the season's", Start.SHOW, 21))
        for ((place, start, id) in places) for (gap in listOf(14L, 100L)) for (answerAfter in listOf(null, 1, 2)) {
            val what = "$place Watched, 3 presses $gap ms apart, ${answerAfter?.let { "the first answer in after press $it" } ?: "the first answer after them all"}"
            val (library, writes) = fastPresses(start, 3, Regex("items/$id/watched$"), if (id == 21) season else ::toWatched, gapMs = gap, answerAfter = answerAfter)
            assertAlternate(what, 3, writes)
            assertEquals("$what: the end the count's (${writes.last()})", writes.last().startsWith("POST"), id in library.watched)
            leave()
        }
    }

    /**
     * The stage's "ends" time keeps up with the clock while it shows: Dune (9 836 s left) shows the time it would end now,
     * and three minutes later, the time three minutes later, as the minute turns.
     */
    @Test
    fun theStagesEndTimeKeepsUpWithTheClock() {
        val wasClock = com.snacks.player.tv.ui.home.HeroClock.now
        // (A second before a minute turns: 2026-11-24 20:00:59 UTC.)
        var now = 1_795_550_459_000L
        com.snacks.player.tv.ui.home.HeroClock.now = { now }
        try {
            launch(Start.HOME, AwkwardLibrary().apply { continueIds = listOf(1, 26, 2) })
            loaded()
            val dune = homeModel()?.hero?.value?.item
            assertEquals("Dune on the stage", 1, dune?.id)
            val left = (((dune!!.userState.durationSeconds ?: dune.durationSeconds)!! - dune.userState.positionSeconds) * 1000).toLong()
            val clock = java.text.SimpleDateFormat("h:mm a", java.util.Locale.US)
            fun endsLine() = compose.onAllNodes(hasText("· ends", substring = true)).fetchSemanticsNodes(atLeastOneRootRequired = false)
                .firstOrNull()?.config?.getOrNull(SemanticsProperties.Text)?.joinToString { it.text }.orEmpty()
            val first = "ends ${clock.format(java.util.Date(now + left))}"
            assertTrue("$first (${endsLine()})", endsLine().endsWith(first))
            now += 3 * 60_000L
            settle(1500)
            val later = "ends ${clock.format(java.util.Date(now + left))}"
            assertTrue("three minutes on: $later (${endsLine()})", endsLine().endsWith(later) && later != first)
        } finally {
            com.snacks.player.tv.ui.home.HeroClock.now = wasClock
        }
    }

    /**
     * A title's page keeps its "ends" time up with the clock while it shows, as the stage does: Dune's page (9 836 s left)
     * and a show's (its next episode under way), each read again three minutes on, as the minute turns.
     */
    @Test
    fun aTitlesPageEndTimeKeepsUpWithTheClock() {
        val wasClock = com.snacks.player.tv.ui.home.HeroClock.now
        try {
            for (start in listOf(Start.FILM, Start.SHOW)) {
                // (A second before a minute turns: 2026-11-24 20:00:59 UTC.)
                var now = 1_795_550_459_000L
                com.snacks.player.tv.ui.home.HeroClock.now = { now }
                launch(start)
                loaded()
                fun endsLine() = compose.onAllNodes(hasText("· ends", substring = true)).fetchSemanticsNodes(atLeastOneRootRequired = false)
                    .firstOrNull()?.config?.getOrNull(SemanticsProperties.Text)?.joinToString { it.text }.orEmpty()
                val first = endsLine()
                assertTrue("$start: an ends line ($first)", first.contains("· ends "))
                now += 3 * 60_000L
                settle(1500)
                val later = endsLine()
                val clock = java.text.SimpleDateFormat("h:mm a", java.util.Locale.US)
                val shift = { line: String -> line.substringAfterLast("· ends ") }
                val was = clock.parse(shift(first))!!.time
                val then = clock.parse(shift(later))!!.time
                assertEquals("$start: three minutes on, its ends time three minutes later ($first, then $later)", 3 * 60_000L, then - was)
                leave()
            }
        } finally {
            com.snacks.player.tv.ui.home.HeroClock.now = wasClock
        }
    }

    /**
     * After a playback the stage reads the title as the card below it has it: Dune played to 60 s (its Continue watching
     * card has that; the page's featured list still has it at 124 s): the stage's progress, its clock and its line are the
     * card's.
     */
    @Test
    fun afterAPlaybackTheStageReadsTheTitleAsItsCardHasIt() {
        val library = AwkwardLibrary().apply { continueIds = listOf(1, 26, 2) }
        launch(Start.HOME, library)
        loaded()
        assertEquals("Dune on the stage", 1, homeModel()?.hero?.value?.item?.id)
        library.playedTo[1] = 60.0
        compose.runOnUiThread { homeModel()!!.load() }
        repeat(2) { loaded() }
        val card = homeModel()!!.state.value.rows.first { it.id == "continue" }.items.first { it.id == 1 }
        val shown = homeModel()?.hero?.value
        assertEquals("the card at 60 s", 60.0, card.userState.positionSeconds, 0.01)
        assertEquals("the stage's title the card's (${shown?.item?.userState})", card.userState, shown?.item?.userState)
        assertEquals("the stage's clock the card's", "1:00 / 2:46:00", shown?.progressClock)
    }

    /**
     * A Continue watching card resumed, played on and Backed to: focus comes back to the card the stage already shows, then
     * its row comes back with the new progress. From the frame the card shows it, the stage shows it too (its new details
     * cross-fading in from that frame: in that frame the old and the new both, then the new alone), never a frame behind the
     * card, and it stays so once the stage's settle after focus has passed: the stage reads the card's entry, not the one
     * focus found on its way back.
     */
    @Test
    fun aContinueCardPlayedOnAndBackedToHasTheStageShowItsProgressWithIt() {
        // (Dune at 10 s, played from a 40 s file Direct Play; the server keeps it a minute in once its session ends.)
        val library = AwkwardLibrary().apply {
            continueIds = listOf(1, 26, 2)
            directFile = media("srt-40s.mkv")
            playedTo[1] = 10.0
        }
        val (graph, _) = launch(Start.HOME, library)
        loaded()
        assertEquals("Dune on the stage", 1, homeModel()?.hero?.value?.item?.id)
        assertTrue("on Dune's card (${focusLabel()})", focusLabel().contains("Dune"))
        val before = focusedCardProgress()
        assertTrue("the card and the stage at its progress ($before, ${stageProgress()})", before != null && stageProgress() == listOf(before))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("it plays (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Player)
        back()
        // Frame by frame (the server's answers taken between them, as on the TV) until well past the stage's settle.
        val frames = ArrayList<Pair<Float?, List<Float>>>()
        repeat(60) {
            network()
            settle(16)
            frames += focusedCardProgress() to stageProgress()
        }
        settle(1000)
        val after = focusedCardProgress()
        println("Stage and card after the Back, a frame each (the card's progress, the stage's): $frames")
        assertTrue("the session ended, as the TV's does (${library.sessionsEnded})", library.sessionsEnded.isNotEmpty() && graph.stateChanges.version.value > 0)
        assertEquals("Home, on Dune's card", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
        assertTrue("the card shows the new progress ($before, then $after)", after != null && after != before)
        val shown = homeModel()?.hero?.value?.item
        val entry = homeModel()?.state?.value?.rows?.firstOrNull { it.id == "continue" }?.items?.firstOrNull { it.id == 1 }
        assertEquals("the stage's title as its card has it, once Home is still", entry?.userState, shown?.userState)
        assertEquals("the stage shows the card's progress, once Home is still", listOf(after), stageProgress())
        val first = frames.indexOfFirst { it.first == after }
        assertTrue("the card took its new progress in the frames looked at ($frames)", first >= 0)
        frames.forEachIndexed { at, (card, stage) ->
            if (card != null) assertTrue("frame $at: the stage shows what the card shows ($card, the stage $stage)", card in stage)
        }
        assertTrue(
            "the stage's change a cross-fade from the card's first frame: the old and the new both (${frames[first].second})",
            frames[first].second.containsAll(listOf(before!!, after!!)),
        )
        val settled = frames.drop(first).indexOfFirst { it.second == listOf(after) }
        assertTrue("then the new alone, within the change's 300 ms (${frames.drop(first).map { it.second }})", settled in 1..24)
    }

    /** The share the progress line of the card with focus shows (null: no card with focus, or none on it). */
    private fun focusedCardProgress(): Float? =
        compose.onAllNodes(hasAnyAncestor(isFocused()) and androidx.compose.ui.test.SemanticsMatcher.keyIsDefined(com.snacks.player.tv.ui.ShownProgress), useUnmergedTree = true)
            .fetchSemanticsNodes(atLeastOneRootRequired = false).firstOrNull()?.config?.getOrNull(com.snacks.player.tv.ui.ShownProgress)

    /** The shares the stage's progress lines show (two while one gives way to the other). */
    private fun stageProgress(): List<Float> =
        compose.onAllNodes(hasTestTag("stage-progress"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false)
            .mapNotNull { it.config.getOrNull(com.snacks.player.tv.ui.ShownProgress) }

    /** The title on Home's stage marked watched on its page: back on Home, the stage shows it watched, as its card does. */
    @Test
    fun theStageShowsAWatchedChangeMadeOnTheTitlesPage() {
        val library = AwkwardLibrary().apply { continueIds = listOf(1, 26, 2) }
        launch(Start.HOME, library)
        loaded()
        assertEquals("Dune on the stage", 1, homeModel()?.hero?.value?.item?.id)
        assertTrue("not watched yet", homeModel()?.hero?.value?.item?.userState?.completed == false)
        compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Detail(1)) }
        loaded()
        toWatched()
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        repeat(2) { loaded() }
        assertTrue("watched on the server", 1 in library.watched)
        back()
        repeat(2) { loaded() }
        assertEquals("Home", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
        val shown = homeModel()?.hero?.value?.item
        val card = homeModel()?.state?.value?.rows?.firstOrNull { it.id == "continue" }?.items?.firstOrNull { it.id == 1 }
        assertEquals("Dune still on the stage", 1, shown?.id)
        assertTrue("the stage shows it watched (${shown?.userState})", shown?.userState?.completed == true)
        assertEquals("the stage as its card", card?.userState, shown?.userState)
    }

    /**
     * A grid's title never takes Home's stage (a Movies card with focus): the stage keeps Home's title. Marked watched
     * elsewhere, the grid asked again (a state change) shows it as it now is, and the stage still has Home's title.
     */
    @Test
    fun aGridsTitleNeverTakesTheStageAndTheGridShowsItAsAskedAgain() {
        val library = AwkwardLibrary().apply { continueIds = listOf(26, 1, 2) }
        val (graph, server) = launch(Start.HOME, library)
        loaded()
        val home = homeModel()?.hero?.value?.item?.id
        assertEquals("Home's first card on the stage", 26, home)
        // (The stage's title at each step, read as the test goes.)
        val stage = ArrayList<Int?>()
        fun watch(ms: Long) = repeat((ms / 100).toInt()) {
            settle(100)
            stage += homeModel()?.hero?.value?.item?.id
        }
        toBar()
        repeat(6) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        repeat(3) { if (!focusLabel().startsWith("card ") || focusInBar() || onChips()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        // (The grid's first line: Dune to Film 1000; Film 1001 begins the second.)
        repeat(6) { key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertEquals("on Film 1001", "card Film 1001", focusLabel())
        watch(1000)
        assertTrue("not watched yet", homeModel()?.state?.value?.library?.firstOrNull { it.id == 1001 }?.userState?.completed == false)
        library.markedWatchedElsewhere(1001)
        compose.runOnUiThread { graph.stateChanges.touch() }
        repeat(3) {
            loaded()
            stage += homeModel()?.hero?.value?.item?.id
        }
        quiet(server)
        watch(500)
        assertTrue("the grid has it watched", homeModel()?.state?.value?.library?.firstOrNull { it.id == 1001 }?.userState?.completed == true)
        assertEquals("the stage on Home's title the whole time ($stage)", listOf(home), stage.distinct())
    }

    @Test
    fun fastPressesOnHomesStageMyListEndAsTheirCount() {
        for (presses in listOf(1, 2, 3)) {
            // (A film first in Continue watching: the stage shows its My List.)
            val (library, writes) = fastPresses(Start.HOME, presses, Regex("items/\\d+/state$"), library = AwkwardLibrary().apply { continueIds = listOf(1, 26, 2) }, find = {
                // Up from the first row to the stage's buttons, then along them to My List.
                repeat(3) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                key(AndroidKeyEvent.KEYCODE_DPAD_UP, 600)
                repeat(4) { if (!focusedText().contains("My List")) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
                assertTrue("on the stage's My List (${focusedText()})", focusedText().contains("My List"))
            })
            assertAlternate("the stage's My List, $presses presses", presses, writes)
            val shown = homeModel()?.hero?.value?.item
            assertTrue("the stage shows a title", shown != null)
            assertEquals("the stage shows the server's state, $presses presses", shown!!.id in library.myList, shown.userState.inMyList)
            leave()
        }
    }

    @Test
    fun aFailedWriteAmongFastPressesLeavesThePageShowingTheServersState() {
        // Three presses, the second refused: the page shows what the server keeps, and the next press turns that over.
        val (library, writes) = fastPresses(Start.FILM, 3, Regex("items/1/state$"), ::toMyList, failSecond = true)
        assertEquals("three writes sent ($writes)", 3, writes.size)
        assertEquals("the page shows the server's state", 1 in library.myList, titlePage()?.state?.value?.item?.userState?.inMyList)
        val before = 1 in library.myList
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertEquals("the next press turns over what is shown", !before, 1 in library.myList)
        assertEquals("and the page shows it", !before, titlePage()?.state?.value?.item?.userState?.inMyList)
    }

    @Test
    fun pressesQueuedBeforeAProfileSwitchAreNeverWrittenAsTheNewProfile() {
        // Three fast presses on a title's My List as Adult, the first write answered late; Kid comes in meanwhile: the
        // two presses still waiting were Adult's, and nothing is written as Kid's.
        val library = AwkwardLibrary()
        val first = java.util.concurrent.atomic.AtomicBoolean(true)
        val gate = java.util.concurrent.CountDownLatch(1)
        val writes = java.util.concurrent.CopyOnWriteArrayList<String>()
        val (graph, _) = launch(Start.FILM, library, household = true, server = { fake ->
            fake.media = { seen: FakeSnacks.Seen ->
                if (seen.method != "GET" && seen.path.substringBefore('?').endsWith("items/1/state")) {
                    writes += seen.authorization.orEmpty()
                    if (first.getAndSet(false)) gate.await(10, java.util.concurrent.TimeUnit.SECONDS)
                }
                library.answer(seen)
            }
        }) { runBlocking { it.auth.activate(1, null) } }
        loaded()
        toMyList()
        repeat(3) {
            tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            settle(50)
        }
        compose.runOnUiThread { graph.auth.leaveProfile() }
        loaded()
        runBlocking { graph.auth.activate(2, "1234") }
        gate.countDown()
        repeat(3) { loaded() }
        assertEquals("Kid is in", 2, graph.auth.state.value.active?.id)
        assertTrue("every write reached the server as Adult, none as Kid ($writes)", writes.isNotEmpty() && writes.all { it == writes.first() })
        // (The two still waiting as Kid came in were Adult's presses: dropped, not sent as Kid.)
        assertEquals("only Adult's first write was sent ($writes)", 1, writes.size)
    }

    /** A key as fast as a remote sends it, and one frame. */
    private fun fast(code: Int) {
        tap(code)
        settle(16)
    }

    /**
     * A key as fast as a remote sends it, by a viewer going by what the screen shows: one held back for a moment (as focus
     * follows a card: HeldKeys) shows only once let through, and the next press waits to see it.
     */
    private fun pressSeen(code: Int) {
        fast(code)
        repeat(150) { if (com.snacks.player.tv.ui.HeldKeys.busy) settle(16) }
    }

    /** Focus on a chip of the page's filter bar. */
    private fun onChips() = compose.onAllNodes(isFocused() and hasAnyAncestor(hasTestTag("page-chips")), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()

    /** Focus on a card of a tab's grid (its label). */
    private fun onGridCard() = focusLabel().startsWith("card ") && !focusInBar() && !onChips() &&
        compose.onAllNodes(isFocused() and hasAnyAncestor(isPopup()), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isEmpty()

    /** From wherever focus is on Home (a grid's card, the bar), to the filter bar's chips, with fast keys. */
    private fun fastToChips() = repeat(10) { if (!onChips()) pressSeen(if (focusInBar()) AndroidKeyEvent.KEYCODE_DPAD_DOWN else AndroidKeyEvent.KEYCODE_DPAD_UP) }

    /** Along the filter bar to the chip whose text starts with [text], with fast keys. */
    private fun fastToChip(text: String) {
        repeat(8) { if (!focusedText().startsWith(text) && !focusLabel().startsWith(text)) pressSeen(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
        repeat(8) { if (!focusedText().startsWith(text) && !focusLabel().startsWith(text)) pressSeen(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
    }

    /** In a filter's menu just opened: down to a choice that is not the current one (no ✓), and Select, with fast keys. */
    private fun fastChooseInMenu() {
        fun inMenu() = compose.onAllNodes(isFocused() and hasAnyAncestor(hasTestTag("filter-menu")), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        repeat(6) { if (!inMenu()) settle(16) }
        repeat(6) { if (!inMenu() || focusLabel().startsWith("✓")) pressSeen(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
    }

    /** From wherever focus is on Home, up to the top bar, with fast keys. */
    private fun fastToBar() = repeat(10) { if (!focusInBar()) pressSeen(AndroidKeyEvent.KEYCODE_DPAD_UP) }

    /**
     * A tab's grid ([tab]), focus on its card [card]; titles come ahead of it on the server ([more]) and the grid is asked
     * again (as after a playback): the answer moves the card down, off the screen, and focus follows it. [choose] runs
     * [frames] frames after the answer is in ([landed]), with keys as fast as a remote's; then a while, and [then] checks.
     * Nothing is left to follow afterwards.
     */
    private fun followMeets(
        frames: Int, choose: () -> Unit, then: () -> Unit,
        tab: String = "Movies", card: String = "card Film 1000", more: (AwkwardLibrary) -> Unit = { it.addedFilms = 24 }, landed: (List<Int>) -> Boolean = { 1200 in it },
    ) {
        val library = AwkwardLibrary()
        val (graph, server) = launch(Start.HOME, library)
        toBar()
        repeat(6) { if (focusedText() != tab) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        repeat(3) { if (!focusLabel().startsWith("card ") || focusInBar() || onChips()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        repeat(3) { key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
        repeat(6) { if (focusLabel() != card) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on the card ($frames frames)", card, focusLabel())
        more(library)
        compose.runOnUiThread { graph.stateChanges.touch() }
        repeat(300) { if (homeModel()?.state?.value?.library?.map { it.id }?.let(landed) != true) network() }
        assertTrue("the grid's answer came ($frames frames)", homeModel()?.state?.value?.library?.map { it.id }?.let(landed) == true)
        repeat(frames) { settle(16) }
        choose()
        settle(1500)
        quiet(server)
        settle(300)
        assertTrue("nothing left to follow ($frames frames)", homeModel()?.focus?.pending == false)
        then()
        leave()
    }

    /** Movies' grid (130 titles: a first page of 120, then 10), focus on the card at [index] of its first line. */
    private fun onMoviesCard(index: Int, textSize: String? = null, setup: AwkwardLibrary.() -> Unit = {}): AwkwardLibrary {
        val library = AwkwardLibrary().apply(setup)
        val (graph, _) = launch(Start.HOME, library)
        moviesGraph = graph
        textSize?.let { size -> compose.runOnUiThread { graph.updateSettings { it.copy(textSize = size) } } }
        toBar()
        repeat(6) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        repeat(3) { if (!onGridCard()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        repeat(6) { if (gridIndex() != 0) key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
        repeat(index) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on the first line's card $index", index, gridIndex())
        return library
    }

    /** The app [onMoviesCard] opened last. */
    private var moviesGraph: AppGraph? = null

    /** The index in its grid of the card with focus (-1: none). */
    private fun gridIndex(): Int {
        if (!onGridCard()) return -1
        return homeModel()?.state?.value?.library.orEmpty().indexOfFirst { "card ${com.snacks.player.tv.data.Catalog.cardTitle(it)}" == focusLabel() }
    }

    /** A press [gap] ms after the one before (its key-down to the next one's), the server answering meanwhile. */
    private fun spaced(code: Int, gap: Long) {
        tap(code)
        network()
        settle((gap - keyMs).coerceAtLeast(0))
    }

    /** Until every kept key has gone and its move is done, and the grid is still. */
    private fun movesDone() {
        repeat(400) { if (com.snacks.player.tv.ui.HeldKeys.busy) { network(); settle(16) } }
        repeat(6) { network(); settle(100) }
    }

    /**
     * Down along a library grid as fast as a remote sends it (presses 16, 50 and 100 ms apart): every press moves one line,
     * in the same column, in every column, past the end of the first page (120 titles) into the next as it comes; then Up
     * the same way back to the first line, and Up again on to the filter bar.
     */
    @Test
    fun downAndUpAlongAGridMoveOneLineAPressAtAnySpeed() {
        for (gap in listOf(16L, 50L, 100L)) for (column in 0 until 6) {
            val what = "presses $gap ms apart, column $column"
            onMoviesCard(column)
            repeat(20) { spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, gap) }
            movesDone()
            assertEquals("$what: 20 Downs, 20 lines down, across the first page's end (${focusLabel()})", column + 120, gridIndex())
            repeat(20) { spaced(AndroidKeyEvent.KEYCODE_DPAD_UP, gap) }
            movesDone()
            assertEquals("$what: 20 Ups, back to the first line (${focusLabel()})", column, gridIndex())
            spaced(AndroidKeyEvent.KEYCODE_DPAD_UP, gap)
            movesDone()
            assertTrue("$what: Up from the first line, the filter bar (${focusLabel()})", onChips())
            leave()
        }
    }

    /**
     * Down past the titles loaded: the next page late (held on the server through the presses, the keys held meanwhile, all
     * acting once it is in), or failing (focus stays on the last line loaded, Up still moves); Down, Down, Select at once
     * opens the card two lines down; a held Down moves a line a repeat; Down into the short last line takes its last card,
     * and Down at the grid's end stays.
     */
    @Test
    fun downPastTheTitlesLoadedAndAtTheGridsEnd() {
        val late = onMoviesCard(2) { laterPagesHeld = true }
        repeat(22) { spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 16) }
        late.laterPagesHeld = false
        movesDone()
        assertEquals("the page late: 20 Downs to its first line, one more into the short last line, one more stays (${focusLabel()})", 128, gridIndex())
        leave()
        onMoviesCard(2) { laterPagesFail = true }
        repeat(21) { spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 16) }
        movesDone()
        assertEquals("the page failing: on the last line loaded (${focusLabel()})", 116, gridIndex())
        spaced(AndroidKeyEvent.KEYCODE_DPAD_UP, 16)
        movesDone()
        assertEquals("then Up, a line up (${focusLabel()})", 110, gridIndex())
        leave()
        onMoviesCard(4)
        val films = homeModel()?.state?.value?.library.orEmpty()
        spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 16)
        spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 16)
        spaced(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 16)
        movesDone()
        loaded()
        assertEquals("Down, Down, Select at once: the card two lines down opens (${screens()})", com.snacks.player.tv.ui.Screen.Detail(films[16].id), screens().last())
        leave()
        onMoviesCard(1)
        hold(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 9)
        movesDone()
        assertEquals("Down held (ten key-downs): ten lines down (${focusLabel()})", 61, gridIndex())
        leave()
        onMoviesCard(5)
        repeat(21) { spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 50) }
        movesDone()
        assertEquals("Down into the short last line (126-129) from its sixth column: its last card (${focusLabel()})", 129, gridIndex())
        spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 50)
        movesDone()
        assertEquals("Down at the grid's end: focus stays (${focusLabel()})", 129, gridIndex())
        leave()
    }

    /**
     * A direction held along a grid (a remote's repeats, 50 ms apart): focus moves while it is held and stops as it is
     * released, within a line, mid-grid, never running on through repeats kept meanwhile; held Up stops in the grid. Past
     * the titles loaded with the next page later than the wait: Down waits once, the Downs after it stay put, and Up acts as
     * soon as that one wait is over (the D-pad never held longer). The grid loaded again (another sort), its next page late
     * again: Down past the end waits for it again (what was given up before is not kept) and moves on.
     */
    @Test
    fun aHeldDirectionStopsAsItIsReleasedAndALatePageHoldsNoLongerThanOneWait() {
        onMoviesCard(2)
        hold(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 14)
        val downReleased = gridIndex()
        movesDone()
        val downRest = gridIndex()
        println("Held keys: Down held 0.75 s, at its release card $downReleased, at rest $downRest")
        assertTrue("held Down: moved while held ($downReleased)", downReleased >= 2 + 6 * 4)
        assertTrue("held Down: released mid-grid, before the first page's end ($downRest)", downRest < 114)
        assertTrue("held Down: stopped within a line of its release ($downReleased, then $downRest)", downRest - downReleased in 0..6)
        hold(AndroidKeyEvent.KEYCODE_DPAD_UP, 9)
        val upReleased = gridIndex()
        movesDone()
        val upRest = gridIndex()
        println("Held keys: Up held 0.5 s, at its release card $upReleased, at rest $upRest")
        assertTrue("held Up: moved up while held ($downRest, then $upReleased)", upReleased < downRest)
        assertTrue("held Up: stopped within a line of its release ($upReleased, then $upRest)", upReleased - upRest in 0..6)
        assertTrue("held Up: still in the grid (${focusLabel()})", onGridCard())
        leave()
        val late = onMoviesCard(2) { laterPagesHeld = true }
        try {
            repeat(19) { spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 50) }
            movesDone()
            assertEquals("on the last line loaded (${focusLabel()})", 116, gridIndex())
            repeat(5) { spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 50) }
            spaced(AndroidKeyEvent.KEYCODE_DPAD_UP, 50)
            var waited = 0L
            while (gridIndex() != 110 && waited < 8000) {
                network()
                settle(16)
                waited += 16
            }
            println("Held keys: the page late, five Downs then Up: Up acted after $waited ms")
            assertEquals("Up acted (${focusLabel()})", 110, gridIndex())
            assertTrue("within one wait of the first Down past the end ($waited ms)", waited <= 3000)
            late.laterPagesHeld = false
            movesDone()
            loaded()
            late.laterPagesHeld = true
            compose.runOnUiThread { homeModel()!!.let { model -> model.applyFilters(model.state.value.filters.copy(sort = "added")) } }
            repeat(40) { network(); settle(50) }
            repeat(3) { if (!onGridCard()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            repeat(6) { if (gridIndex() % 6 != 0) key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
            repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            val reloadedFrom = gridIndex()
            assertTrue("the grid loaded again: on a card in the third column (${focusLabel()})", reloadedFrom >= 0 && reloadedFrom % 6 == 2)
            repeat((116 - reloadedFrom) / 6) { spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 50) }
            movesDone()
            assertEquals("the grid loaded again: on its last line loaded (${focusLabel()})", 116, gridIndex())
            spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 50)
            repeat(10) { network(); settle(50) }
            late.laterPagesHeld = false
            movesDone()
            assertEquals("the grid loaded again: Down past its end waited for the next page and moved (${focusLabel()})", 122, gridIndex())
        } finally {
            late.laterPagesHeld = false
        }
        movesDone()
        leave()
    }

    /**
     * Past the titles loaded, the next page later than the wait and then failing: the next Down at the end asks for it
     * again (a Down there never does nothing), and once it is in, Down moves into it.
     */
    @Test
    fun downAtTheEndAsksAgainForAPageThatFailedAfterTheWait() {
        val library = onMoviesCard(2) { laterPagesHeld = true }
        try {
            repeat(19) { spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 50) }
            movesDone()
            assertEquals("on the last line loaded (${focusLabel()})", 116, gridIndex())
            spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 50)
            movesDone()
            // The page let go, failing.
            library.laterPagesFail = true
            library.laterPagesHeld = false
            repeat(20) { network(); settle(50) }
            assertEquals("the page failed: still on the last line loaded (${focusLabel()})", 116, gridIndex())
            library.laterPagesFail = false
            val asked = library.laterPageAsks.get()
            spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 50)
            repeat(20) { network(); settle(50) }
            assertTrue("Down at the end asked for the page again (${library.laterPageAsks.get()} asks, $asked before)", library.laterPageAsks.get() > asked)
            spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 50)
            movesDone()
            assertEquals("once it is in, Down moves into it (${focusLabel()})", 122, gridIndex())
        } finally {
            library.laterPagesHeld = false
        }
        leave()
    }

    /**
     * The grid asked again in place (as after a playback: the same titles from the top, as many as were loaded, the grid
     * never empty meanwhile) while its next page was on its way past the wait: Down at the end waits for the next page
     * again and moves into it.
     */
    @Test
    fun downAtTheEndAfterTheGridIsAskedAgainInPlace() {
        val library = onMoviesCard(2) { laterPagesHeld = true }
        try {
            // (Slowly, each press once the last has shown: the first page's end reached the same way on any code.)
            repeat(19) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 300) }
            movesDone()
            assertEquals("on the last line loaded (${focusLabel()})", 116, gridIndex())
            spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 50)
            movesDone()
            val firstAsks = library.firstPageAsks.get()
            compose.runOnUiThread { moviesGraph!!.stateChanges.touch() }
            repeat(20) { network(); settle(50) }
            val after = homeModel()!!.state.value.library
            assertTrue("asked again in place: the first page asked for again (${library.firstPageAsks.get()}, $firstAsks before), the grid still its 120 titles (${after.size})", library.firstPageAsks.get() > firstAsks && after.size == 120)
            assertEquals("still on its card (${focusLabel()})", 116, gridIndex())
            spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 50)
            repeat(10) { network(); settle(50) }
            library.laterPagesHeld = false
            movesDone()
            assertEquals("Down at the end waited for the next page and moved into it (${focusLabel()})", 122, gridIndex())
        } finally {
            library.laterPagesHeld = false
        }
        leave()
    }

    /**
     * A grid's cut caption (Movies: the long title's) scrolled away and back on: laid out from the cut kept, never cut again
     * (CutText keeps its cuts by words, style, lines and width).
     */
    @Test
    fun aCutCaptionScrolledAwayAndBackIsNotCutAgain() {
        onMoviesCard(1)
        settle(500)
        fun longCaptionCut() = compose.onAllNodes(androidx.compose.ui.test.SemanticsMatcher.keyIsDefined(com.snacks.player.tv.ui.CutFrom), useUnmergedTree = true)
            .fetchSemanticsNodes(atLeastOneRootRequired = false).any { it.config[com.snacks.player.tv.ui.CutFrom].startsWith("The Extraordinarily") }
        assertTrue("the long title's caption cut", longCaptionCut())
        repeat(8) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 300) }
        assertTrue("its line scrolled away (${focusLabel()})", !longCaptionCut())
        val before = com.snacks.player.tv.ui.Cuts.workedOut
        repeat(8) { key(AndroidKeyEvent.KEYCODE_DPAD_UP, 300) }
        settle(500)
        assertTrue("its line back on, the caption cut (${focusLabel()})", longCaptionCut())
        assertEquals("not cut again", before, com.snacks.player.tv.ui.Cuts.workedOut)
    }

    /**
     * What CutText costs while a grid scrolls (set SNACKS_TEXT_COST to measure): Movies at Large (its first page of 120
     * titles, every caption a cut text), Down along it a line at a time, every frame laid out and drawn and timed; with
     * CutText, and with the platform's Text (timing builds' `plaintext`), in turn, three rounds of each.
     */
    @Test
    fun gridScrollingCostWithAndWithoutCutText() {
        org.junit.Assume.assumeTrue("set SNACKS_TEXT_COST to measure", System.getenv("SNACKS_TEXT_COST") != null)
        val medians = LinkedHashMap<String, MutableList<Double>>()
        val means = LinkedHashMap<String, MutableList<Double>>()
        try {
            repeat(3) {
                for (plain in listOf(false, true)) {
                    com.snacks.player.tv.PerfSwitches.apply(true, if (plain) "plaintext" else "")
                    onMoviesCard(2, textSize = "large")
                    repeat(3) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                    val frames = ArrayList<Long>()
                    repeat(16) {
                        tap(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
                        repeat(12) {
                            val began = System.nanoTime()
                            compose.mainClock.advanceTimeBy(16)
                            shadowOf(Looper.getMainLooper()).idle()
                            drawWindows()
                            frames += System.nanoTime() - began
                        }
                        network()
                    }
                    val label = if (plain) "platform Text" else "CutText"
                    medians.getOrPut(label) { ArrayList() } += frames.sorted()[frames.size / 2] / 1e6
                    means.getOrPut(label) { ArrayList() } += frames.average() / 1e6
                    leave()
                }
            }
        } finally {
            com.snacks.player.tv.PerfSwitches.apply(true, "")
        }
        for (label in medians.keys) {
            println("Text cost: $label, frame median ms per round ${medians.getValue(label).map { "%.2f".format(it) }}, mean ${means.getValue(label).map { "%.2f".format(it) }}")
        }
        assertEquals("both measured, three rounds each", listOf(3, 3), medians.values.map { it.size })
    }

    /**
     * Search's results (films four to a line, then a section a kind): Down from a result, slowly (each press once the last
     * has shown) and as fast as a remote sends it (16 and 50 ms apart), in each of the first line's columns, lands on the
     * same result each time.
     */
    @Test
    fun downThroughSearchResultsLandsAlikeSlowAndFast() {
        fun results(column: Int) {
            launch(Start.SEARCH)
            loaded()
            for (letter in listOf("M", "A")) {
                val nodes = compose.onAllNodes(hasText(letter) and hasClickAction())
                val left = nodes.fetchSemanticsNodes().withIndex().minByOrNull { it.value.boundsInRoot.left }!!.index
                nodes[left].requestFocus()
                settle(100)
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            }
            loaded()
            repeat(8) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            repeat(column) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            assertTrue("on a result (${focusLabel()})", focusLabel().startsWith("card "))
        }
        for (column in 0 until 4) {
            results(column)
            val slow = (1..7).map { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 600); focusLabel() }
            leave()
            for (gap in listOf(16L, 50L)) {
                results(column)
                repeat(7) { spaced(AndroidKeyEvent.KEYCODE_DPAD_DOWN, gap) }
                movesDone()
                assertEquals("column $column, Downs $gap ms apart: where seven slow Downs land ($slow)", slow.last(), focusLabel())
                leave()
            }
        }
    }

    /**
     * Right on the last card of a line, nothing to its right, stays on it, as at every far edge, in every grid: Movies
     * filtered to five films (one line, the filter bar above it: Right went up to its chips) and to seven to eleven (a
     * last line of one to five under a full one: Right went up into the line above), TV Shows (three), Music's Albums
     * (three) and Artists (two), My List (three), and Search's results (a section's line of two). Each line is walked
     * Right to its end, then Right again; every grid is tried, and all that let focus go are named.
     */
    @Test
    fun rightOnALinesLastCardStaysOnItInEveryGrid() {
        val escapes = ArrayList<String>()
        fun holds(where: String) {
            if (!focusLabel().startsWith("card ")) {
                escapes += "$where: not on a card to begin with (${focusLabel()})"
                return
            }
            var presses = 0
            while (presses++ < 10) {
                val was = focusLabel()
                key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
                if (!focusLabel().startsWith("card ") || focusInBar() || onChips()) {
                    escapes += "$where: Right from $was left the grid, to ${focusedText()} (${focusLabel()})"
                    return
                }
                if (focusLabel() == was) break
            }
            val last = focusLabel()
            repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            if (focusLabel() != last) escapes += "$where: Right again from $last went to ${focusedText()} (${focusLabel()})"
        }
        fun tab(name: String, library: AwkwardLibrary = AwkwardLibrary(), where: String = name, then: () -> Unit = {}) {
            launch(Start.HOME, library)
            toBar()
            repeat(6) { if (focusedText() != name) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            assertEquals("on $name", name, focusedText())
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            then()
            repeat(3) { if (!onGridCard()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            holds(where)
            leave()
        }
        // Movies filtered to five films (one line), then to seven to eleven (a full line, and a last line of one to five).
        for (films in listOf(5, 7, 8, 9, 10, 11)) tab("Movies", AwkwardLibrary().apply { filteredMovies = films }, "Movies filtered to $films") {
            compose.runOnUiThread { homeModel()!!.applyFilters(com.snacks.player.tv.data.LibraryFilters(watched = "true")) }
            loaded()
            assertEquals("$films films", films, homeModel()?.state?.value?.library?.size)
            if (films > 6) {
                repeat(3) { if (!onGridCard()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                repeat(6) { if (gridIndex() != 0) key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
                key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
                assertEquals("$films films: on the last line's first card", 6, gridIndex())
            }
        }
        tab("TV Shows")
        tab("Music", where = "Music's Albums")
        tab("Music", where = "Music's Artists") {
            compose.runOnUiThread { homeModel()!!.selectMusic("artist") }
            loaded()
        }
        tab("My List")
        launch(Start.SEARCH)
        loaded()
        for (letter in listOf("M", "A")) {
            val nodes = compose.onAllNodes(hasText(letter) and hasClickAction())
            val left = nodes.fetchSemanticsNodes().withIndex().minByOrNull { it.value.boundsInRoot.left }!!.index
            nodes[left].requestFocus()
            settle(100)
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        }
        loaded()
        repeat(8) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        // Search's Movies (fourteen films, four to a line, its last line two): the end of every line, the short one too.
        val trail = ArrayList<String>()
        for (line in 1..4) {
            holds("Search's Movies, line $line")
            trail += focusLabel()
            if (line < 4) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        }
        // (From the short line's last card: Left to its first, then down to the Shows' first card.)
        key(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
        trail += focusLabel()
        repeat(12) { if (focusLabel() != "card Severance") { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN); trail += focusLabel() } }
        assertEquals("on Search's Shows (by ${trail.map { it.take(24) }})", "card Severance", focusLabel())
        holds("Search's Shows")
        println("Right at a line's end: ${if (escapes.isEmpty()) "held in every grid" else escapes.joinToString("; ")}")
        assertTrue("Right at a line's end held in every grid:\n${escapes.joinToString("\n")}", escapes.isEmpty())
    }

    /**
     * A key right after Back to a filtered grid its title left on its page (Movies, Unwatched; the third card opened and
     * marked watched there): the grid came back without it, focus goes back to the card now in its place, and a Left
     * pressed 16, 50, 100, 131, 150, 172 or 250 ms after the Back (the TV lost one up to 131 ms, applied one from 172) acts
     * as a slow Left does, from that card. None is lost.
     */
    @Test
    fun aKeyRightAfterBackToAGridItsTitleLeftActsAsASlowOne() {
        fun round(gap: Long): String {
            val library = AwkwardLibrary().apply { watchedFilterApplies = true }
            launch(Start.HOME, library)
            toBar()
            repeat(6) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            compose.runOnUiThread { homeModel()!!.applyFilters(com.snacks.player.tv.data.LibraryFilters(watched = "false")) }
            loaded()
            repeat(3) { if (!onGridCard()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            repeat(6) { if (gridIndex() != 0) key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
            repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            assertEquals("Left $gap ms after Back: on the third card", 2, gridIndex())
            val opened = focusLabel()
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertTrue("Left $gap ms after Back: its page (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
            toWatched()
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            repeat(2) { loaded() }
            back()
            var waited = 0L
            while (waited < gap) {
                network()
                settle(minOf(16L, gap - waited))
                waited += 16
            }
            tap(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
            movesDone()
            settle(1500)
            assertEquals("Left $gap ms after Back: Home", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
            assertTrue("Left $gap ms after Back: the title left the grid", homeModel()?.state?.value?.library.orEmpty().none { "card ${com.snacks.player.tv.data.Catalog.cardTitle(it)}" == opened })
            val landed = "${focusLabel()} (grid card ${gridIndex()})"
            leave()
            return landed
        }
        val slow = round(1500)
        assertTrue("a slow Left: from the card in the title's place to the one before it ($slow)", slow.endsWith("(grid card 1)"))
        val fast = listOf(16L, 50L, 100L, 131L, 150L, 172L, 250L).associateWith { round(it) }
        println("A Left after Back to the grid its title left: slow $slow, then $fast")
        fast.forEach { (gap, landed) -> assertEquals("a Left $gap ms after Back: as a slow Left", slow, landed) }
    }

    /**
     * A key right after Back, as a slow one, from a card focus comes back to that is not on the screen's first frames: a grid
     * card on a line scrolled on (Movies, its fourth line), and a Home row's card (a film in a row of posters). Right 16, 50
     * and 100 ms after the Back lands where a slow Right lands.
     */
    @Test
    fun aKeyRightAfterBackActsAsASlowOneOnAScrolledLineAndAHomeRow() {
        fun round(where: String, gap: Long, open: () -> Unit): String {
            launch(Start.HOME)
            open()
            val opened = focusLabel()
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertTrue("$where, $gap ms: its page (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
            back()
            var waited = 0L
            while (waited < gap) {
                network()
                settle(minOf(16L, gap - waited))
                waited += 16
            }
            tap(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
            movesDone()
            settle(1500)
            val landed = focusLabel()
            leave()
            return "$opened, then $landed"
        }
        val ways = listOf<Pair<String, () -> Unit>>(
            "a grid card on a line scrolled on" to {
                toBar()
                repeat(6) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                loaded()
                repeat(3) { if (!onGridCard()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                repeat(6) { if (gridIndex() != 0) key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
                repeat(3) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
                assertEquals("on the fourth line's third card", 20, gridIndex())
            },
            "a Home row's card" to {
                repeat(10) { if (!focusLabel().startsWith("card Shows")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
                assertTrue("on the Shows row's second card (${focusLabel()})", focusLabel().startsWith("card Shows #1"))
            },
        )
        val seen = ArrayList<String>()
        for ((where, open) in ways) {
            val slow = round(where, 1500, open)
            for (gap in listOf(16L, 50L, 100L)) {
                val fast = round(where, gap, open)
                seen += "$where, $gap ms: $fast"
                assertEquals("$where, a Right $gap ms after Back: as a slow Right ($slow)", slow, fast)
            }
        }
        println("A Right after Back: $seen")
    }

    /**
     * Back from an episode while Up Next's card is up (focus on its Play now), with an album paused before (the video
     * released it) and without one: focus comes back to the episode's row on the show's page, not to the top bar.
     */
    @Test
    fun backFromAnEpisodeWithUpNextUpComesBackToItsRow() {
        val tracks = (1..2).map { com.snacks.player.tv.api.Item(id = 960 + it, type = "track", title = "Song $it", durationSeconds = 30.0) }
        for (loadedBefore in listOf(false, true)) {
            val what = if (loadedBefore) "an album paused before" else "no album"
            val library = AwkwardLibrary().apply {
                chainOn = true
                busyEveryThird = false
                directFile = media("srt-40s.mkv")
                episodesDirect = true
            }
            val (graph, _) = launch(Start.SHOW, library)
            if (loadedBefore) {
                compose.runOnUiThread { graph.music.play(null, tracks, 0) }
                loaded()
                compose.runOnUiThread { graph.music.pause() }
                loaded()
            }
            repeat(6) { if (!focusLabel().startsWith("episode")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            val row = focusLabel()
            assertTrue("$what: on an episode's row ($row)", row.startsWith("episode"))
            // (Its title, as the row reads: "1, Good News About Hell, 55m".)
            val episode = focusedText().split(", ").getOrNull(1).orEmpty()
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertTrue("$what: the episode plays (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Player)
            var frames = 0
            while (playerModel()?.state?.value?.countdown == null && frames++ < 1700) {
                settle(16)
                if (frames % 6 == 0) network()
            }
            assertTrue("$what: Up Next's card up (${playerModel()?.state?.value?.countdown})", playerModel()?.state?.value?.countdown != null)
            settle(300)
            // (Back first puts the card away, as designed; the next leaves the player.)
            var backs = 0
            while (screens().last() is com.snacks.player.tv.ui.Screen.Player && backs++ < 3) {
                back()
                repeat(2) { loaded() }
            }
            assertTrue("$what: the show's page (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
            println("Back from an episode with Up Next up, $what: $backs Backs, focus on ${focusedText()} (${focusLabel()}), the row was $row")
            assertTrue("$what: focus not in the bar (${focusedText()}, ${focusLabel()})", !focusInBar())
            assertTrue("$what: focus back on the episode's row ($episode: ${focusedText()})", episode.isNotEmpty() && focusedText().contains(episode))
            compose.runOnUiThread { graph.music.stop() }
            leave()
        }
    }

    @Test
    fun aFilterChosenAsAGridReloadMovesTheCardWithFocusKeepsFocusOffTheGrid() {
        for (frames in listOf(0, 1, 2, 6)) followMeets(frames, choose = {
            fastToChips()
            fastToChip("Genre")
            fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            fastChooseInMenu()
        }, then = {
            assertTrue("$frames frames: a filter chosen (${homeModel()?.state?.value?.filters})", homeModel()?.state?.value?.filters != com.snacks.player.tv.data.LibraryFilters())
            assertTrue("$frames frames: focus on the filter bar, not pulled into the grid (${focusedText()}, ${focusLabel()})", onChips())
        })
    }

    @Test
    fun aSortChosenAsAGridReloadMovesTheCardWithFocusKeepsFocusOffTheGrid() {
        val first = com.snacks.player.tv.data.LibraryChips.SORTS.first().second
        for (frames in listOf(0, 1, 2, 6)) followMeets(frames, choose = {
            fastToChips()
            fastToChip(first)
            fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            fastChooseInMenu()
        }, then = {
            assertTrue("$frames frames: another sort chosen (${homeModel()?.state?.value?.filters})", homeModel()?.state?.value?.filters?.sort != com.snacks.player.tv.data.LibraryFilters().sort)
            assertTrue("$frames frames: focus on the filter bar, not pulled into the grid (${focusedText()}, ${focusLabel()})", onChips())
        })
    }

    @Test
    fun aMusicSectionChosenAsAGridReloadMovesTheCardWithFocusKeepsFocusOffTheGrid() {
        for (frames in listOf(0, 1, 2, 6)) followMeets(frames, tab = "Music", card = "card Empty Album", more = { it.addedAlbums = 12 }, landed = { 4100 in it }, choose = {
            repeat(10) { if (focusedText() != "Albums" && focusedText() != "Artists") pressSeen(if (focusInBar()) AndroidKeyEvent.KEYCODE_DPAD_DOWN else AndroidKeyEvent.KEYCODE_DPAD_UP) }
            repeat(3) { if (focusedText() != "Artists") pressSeen(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        }, then = {
            assertEquals("$frames frames: Artists chosen", "artist", homeModel()?.state?.value?.musicType)
            assertEquals("$frames frames: focus stays on the section, not pulled into the grid (${focusLabel()})", "Artists", focusedText())
        })
    }

    @Test
    fun aMenuOpenedAsAGridReloadMovesTheCardWithFocusKeepsFocusInIt() {
        for (frames in listOf(0, 1, 2, 6)) followMeets(frames, choose = {
            fastToChips()
            fastToChip("Genre")
            fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        }, then = {
            assertTrue("$frames frames: the menu is open", compose.onAllNodes(hasTestTag("filter-menu"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
            assertTrue("$frames frames: focus in the menu (${focusedText()})", compose.onAllNodes(isFocused() and hasAnyAncestor(hasTestTag("filter-menu")), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
            back()
            loaded()
            assertTrue("$frames frames: closed, focus back on its chip (${focusedText()}, ${focusLabel()})", onChips())
        })
    }

    @Test
    fun searchChosenAsAGridReloadMovesTheCardWithFocusOpensWithFocusInIt() {
        for (frames in listOf(0, 1, 2, 6)) followMeets(frames, choose = {
            fastToBar()
            repeat(8) { if (focusedText() != "Search") pressSeen(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        }, then = {
            assertEquals("$frames frames: Search open", com.snacks.player.tv.ui.Screen.Search, screens().last())
            assertTrue("$frames frames: focus somewhere on it (${focusedText()})", focusedNode() != null)
        })
    }

    @Test
    fun theAccountMenuOpenedAsAGridReloadMovesTheCardWithFocusKeepsFocusInIt() {
        for (frames in listOf(0, 1, 2, 6)) followMeets(frames, choose = {
            fastToBar()
            repeat(10) { fast(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        }, then = {
            assertTrue("$frames frames: the account menu is open", compose.onAllNodes(hasTestTag("account-menu"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
            assertTrue("$frames frames: focus in it (${focusedText()})", compose.onAllNodes(isFocused() and hasAnyAncestor(hasTestTag("account-menu")), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
        })
    }

    /**
     * Keys pressed as focus follows a card a reload moved off the screen (0, 1, 2 or 6 frames after the answer, as fast as a
     * remote's): none is lost and none acts on the top bar. Each acts, in order, once focus is on the card, as slow presses
     * would (each once the grid is still again): down two rows, up one, and Select opens the card a row below the one
     * followed. A lone Select, and Select first: the card followed opens. Up to the filter bar and Select: its menu opens,
     * and the keys behind go to it.
     */
    @Test
    fun keysPressedAsFocusFollowsAMovedCardAllActOnceItIsThere() {
        fun opened(frames: Int, what: String, rows: Int) {
            val films = homeModel()?.state?.value?.library.orEmpty()
            val card = films.getOrNull(films.indexOfFirst { it.id == 1000 } + 6 * rows)
            assertTrue("$frames frames, $what: the card", card != null)
            assertEquals("$frames frames, $what: Select opens it (${screens()})", com.snacks.player.tv.ui.Screen.Detail(card!!.id), screens().last())
        }
        for (frames in listOf(0, 1, 2, 6)) followMeets(frames, choose = {
            fast(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            fast(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            fast(AndroidKeyEvent.KEYCODE_DPAD_UP)
            fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        }, then = { opened(frames, "Down, Down, Up, Select", 1) })
        for (frames in listOf(0, 1, 2, 6)) followMeets(frames, choose = {
            fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        }, then = { opened(frames, "Select", 0) })
        for (frames in listOf(0, 1, 2, 6)) followMeets(frames, choose = {
            fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            fast(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        }, then = {
            opened(frames, "Select, then Down", 0)
            assertEquals("$frames frames, Select, then Down: one page opened", 2, screens().size)
        })
        // Up out of the grid to the filter bar, Select (its menu opens: a window of its own), Down, Select: the keys after
        // the Select go to the menu, and a choice is made in it.
        for (frames in listOf(0, 1, 2, 6)) followMeets(frames, choose = {
            val films = homeModel()?.state?.value?.library.orEmpty()
            repeat(films.indexOfFirst { it.id == 1000 } / 6 + 1) { fast(AndroidKeyEvent.KEYCODE_DPAD_UP) }
            fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            fast(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        }, then = {
            assertTrue("$frames frames, Up to the bar's chips, Select, Down, Select: a choice made (${homeModel()?.state?.value?.filters})", homeModel()?.state?.value?.filters != com.snacks.player.tv.data.LibraryFilters())
            assertTrue("$frames frames: the menu closed", compose.onAllNodes(hasTestTag("filter-menu"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isEmpty())
            assertEquals("$frames frames: still Home", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
            assertTrue("$frames frames: focus on the filter bar (${focusedText()}, ${focusLabel()})", onChips())
        })
    }

    /**
     * Seeded rounds: a grid's reload moves the card with focus (by a random count of titles, on or off the screen), and a
     * random choice comes a random count of frames after the answer, its keys held as a remote's (16, 48 or 96 ms): nothing,
     * a move along the grid, Up out of it, a filter's menu, a filter, a tab, Search or the account menu. A choice that
     * takes focus out of the grid keeps it there (never pulled back to the card); with none, focus follows the card, on the
     * screen; nothing is left to follow; focus is never off the screen.
     */
    @Test
    fun randomChoicesAsAGridReloadMovesTheCardWithFocus() {
        val random = Random(SEED_SHIFT * 1000L + 2400)
        val wasKeyMs = keyMs
        try {
            repeat(12) { round ->
                val ahead = random.nextInt(1, 31)
                val frames = random.nextInt(0, 7)
                keyMs = longArrayOf(16, 48, 96)[random.nextInt(3)]
                val choice = random.nextInt(8)
                val what = "round $round: $ahead ahead, choice $choice after $frames frames, keys held $keyMs ms"
                var leftGrid = false
                followMeets(frames, more = { it.addedFilms = ahead }, landed = { ids -> ids.contains(1200) }, choose = {
                    when (choice) {
                        1 -> fast(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
                        2 -> { pressSeen(AndroidKeyEvent.KEYCODE_DPAD_UP); leftGrid = focusedNode() != null && !onGridCard() }
                        3 -> { fastToChips(); fastToChip("Genre"); fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER) }
                        4 -> { fastToChips(); fastToChip("Decade"); fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER); fastChooseInMenu() }
                        5 -> { fastToBar(); fast(AndroidKeyEvent.KEYCODE_DPAD_RIGHT); fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER) }
                        6 -> { fastToBar(); repeat(8) { if (focusedText() != "Search") pressSeen(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }; fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER) }
                        7 -> { fastToBar(); repeat(10) { fast(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }; fast(AndroidKeyEvent.KEYCODE_DPAD_CENTER) }
                        else -> Unit
                    }
                }, then = {
                    assertTrue("$what: focus somewhere", focusedNode() != null)
                    assertTrue("$what: focus on the screen (${focusLabel()})", !offScreenFocus())
                    when (choice) {
                        0 -> assertEquals("$what: focus followed the card", "card Film 1000", focusLabel())
                        1 -> assertTrue("$what: focus on a card of the grid (${focusLabel()})", onGridCard())
                        // (Out of the grid at once: never pulled back. Pressed while focus was on its way to the card: held, it
                        // acts from the card once focus is there, up a row: the card is never on the grid's first row here.)
                        2 -> if (leftGrid) assertTrue("$what: focus stays out of the grid (${focusedText()}, ${focusLabel()})", !onGridCard()) else assertTrue("$what: on a card of the grid (${focusLabel()})", onGridCard())
                        3 -> assertTrue("$what: the menu keeps focus", compose.onAllNodes(isFocused() and hasAnyAncestor(hasTestTag("filter-menu")), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
                        4 -> assertTrue("$what: focus on the filter bar (${focusedText()})", onChips())
                        5 -> assertTrue("$what: the tab chosen keeps focus (${focusedText()})", focusInBar())
                        6 -> assertEquals("$what: Search open", com.snacks.player.tv.ui.Screen.Search, screens().last())
                        7 -> assertTrue("$what: the account menu keeps focus", compose.onAllNodes(isFocused() and hasAnyAncestor(hasTestTag("account-menu")), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
                    }
                })
            }
        } finally {
            keyMs = wasKeyMs
        }
    }

    @Test
    fun musicQueueEditsKeepTheCurrentSongAndFollowTheDisplayedOrderEvenOnShuffle() {
        val (graph, _) = launch(Start.HOME)
        val music = graph.music
        val tracks = (1..6).map { com.snacks.player.tv.api.Item(900 + it, type = "track", title = "Song $it", durationSeconds = 180.0) }
        val album = com.snacks.player.tv.api.Item(600, type = "album", title = "First")
        val other = album.copy(id = 601, title = "Second")
        compose.runOnUiThread {
            music.play(album, tracks, 1)
            music.pause()
            music.toggleShuffle()
            music.cycleRepeat()
            val playing = music.state.value.current
            val remaining = music.state.value.order.drop(2).map { tracks[it].id }
            music.enqueue(other, listOf(tracks[3], tracks[4].copy(available = false), tracks[5]), next = true)
            music.enqueue(album, listOf(tracks[1]), next = false)
            val s = music.state.value
            assertEquals(listOf(901, 902, 904, 906) + remaining + 902, s.order.map { s.entries[it].track.id })
            assertEquals(9, s.entries.map { it.key }.distinct().size)
            assertEquals(playing, s.current)
            assertTrue(s.shuffle)
            assertEquals(androidx.media3.common.Player.REPEAT_MODE_ALL, s.repeat)
            assertFalse(music.playRequested)
            music.next()
            assertEquals(904, music.state.value.current?.id)
            assertEquals("Second", music.state.value.album?.title)
            music.next()
            assertEquals(906, music.state.value.current?.id)
            for (id in remaining + listOf(902, 901)) {
                music.next()
                assertEquals(id, music.state.value.current?.id)
                assertEquals("First", music.state.value.album?.title)
            }
            music.toggleShuffle()
            assertEquals(s.entries.indices.toList(), music.state.value.order)
            assertFalse(music.playRequested)
            music.stop()
        }
    }

    // Hold the stream open so Media3 doesn't skip past a missing track while the menu is open.
    private fun holdMusicStream(fake: FakeSnacks) {
        val answer = fake.media
        fake.media = { request ->
            if (request.path.substringBefore('?').endsWith("/stream"))
                okhttp3.mockwebserver.MockResponse().setSocketPolicy(okhttp3.mockwebserver.SocketPolicy.NO_RESPONSE)
            else answer?.invoke(request)
        }
    }

    @Test
    fun theRemoteMenuQueuesAnAlbumFromItsCardWithoutLeavingTheArtist() {
        val (graph, _) = launch(Start.ARTIST, server = ::holdMusicStream)
        loaded()
        repeat(8) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("card First Album", focusLabel())
        val card = requireNotNull(focusedNode()).fetchSemanticsNode().id
        key(AndroidKeyEvent.KEYCODE_MENU)
        assertTrue("menu on Play next: ${focusedText()}", focusedText().contains("Play next"))
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        assertEquals("focus returns to the same album", card, focusedNode()?.fetchSemanticsNode()?.id)
        assertEquals(listOf(41, 42, 43, 44), graph.music.state.value.entries.map { it.track.id })
        assertEquals("First Album", graph.music.state.value.from?.title)
        assertTrue(graph.music.playRequested)
        compose.runOnUiThread { graph.music.stop() }
    }

    @Test
    fun holdingASongQueuesJustThatSongAndTheAlbumButtonAppendsTheWholeAlbum() {
        val (graph, _) = launch(Start.ALBUM, server = ::holdMusicStream)
        loaded()
        val music = graph.music
        val first = com.snacks.player.tv.api.Item(920, type = "track", title = "First song")
        compose.runOnUiThread {
            music.enqueue(null, listOf(first, first.copy(id = 921)), next = false)
            assertTrue(music.playRequested)
            music.pause()
        }
        compose.onNode(hasText("Opening") and hasClickAction()).requestFocus()
        settle(200)
        hold(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 3)
        settle(600)
        assertTrue("queue menu opens on Play next: ${focusedText()}", focusedText().contains("Play next"))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        assertEquals(listOf(920, 41, 921), music.state.value.entries.map { it.track.id })
        assertFalse(music.playRequested)
        assertTrue("focus returns to the song", focusedText().contains("Opening"))
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        repeat(3) { if (focusLabel() != "Queue") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("queue button focused", "Queue", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        assertTrue("queue opened: ${focusedText()}", focusedText().contains("Play next"))
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertTrue("append focused: ${focusedText()}", focusedText().contains("Add to queue"))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        assertEquals(listOf(920, 41, 921, 41, 42, 43, 44), music.state.value.entries.map { it.track.id })
        assertFalse(music.playRequested)
        compose.runOnUiThread { music.stop() }
    }

    @Test
    fun anAlbumThatPlayedToItsEndStartsAgainFromItsFirstTrack() {
        val (graph, _) = launch(Start.HOME)
        val tracks = (1..3).map { com.snacks.player.tv.api.Item(id = 900 + it, type = "track", title = "Song $it", durationSeconds = 30.0) }
        val music = graph.music
        compose.runOnUiThread { music.play(null, tracks, 2) }
        settle(100)
        compose.runOnUiThread { music.queueEnded() }
        assertEquals("back on the first track", 0, music.state.value.index)
        assertTrue("paused", !music.playRequested)
        compose.runOnUiThread { music.toggle() }
        assertTrue("Play starts it", music.playRequested)
        compose.runOnUiThread { music.next() }
        assertEquals("Next moves on", 1, music.state.value.index)
        compose.runOnUiThread { music.previous() }
        assertEquals("Previous moves back", 0, music.state.value.index)
        compose.runOnUiThread { music.stop() }
    }

    @Test
    fun searchTypingShowsResultsFromTheirTopKeepsTheFieldsEndAndAHeldDeleteDeletesOn() {
        launch(Start.SEARCH)
        loaded()
        fun typeKey(letter: String) {
            // The keypad's key (the leftmost of the nodes with that label).
            val nodes = compose.onAllNodes(hasText(letter) and hasClickAction())
            val left = nodes.fetchSemanticsNodes().withIndex().minByOrNull { it.value.boundsInRoot.left }!!.index
            nodes[left].requestFocus()
            settle(100)
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        }
        "MAT".forEach { typeKey(it.toString()) }
        loaded()
        // "mat" finds no films (TV Shows first); Delete: "ma" finds them, and the results start at their top.
        compose.onNode(hasText("⌫  Delete") and hasClickAction()).requestFocus()
        settle(100)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        // The first film (the Movies section's first card) is on screen, above the first show.
        val film = compose.onAllNodes(hasText("Dune: Part Two", substring = true)).fetchSemanticsNodes().map { it.boundsInRoot }.filter { it.top > 100f }
        val show = compose.onAllNodes(hasText("Severance", substring = true)).fetchSemanticsNodes().map { it.boundsInRoot }.filter { it.top > 100f }
        assertTrue("the films first, on screen ($film, $show)", film.isNotEmpty() && (show.isEmpty() || film.minOf { it.top } < show.minOf { it.top }))
        // A long query: the field keeps its end in view.
        val long = "ma" + "1".repeat(30)
        repeat(30) { typeKey("1") }
        loaded()
        val field = compose.onAllNodes(hasText(long)).fetchSemanticsNodes().firstOrNull()?.boundsInRoot
        assertTrue("the query in the field", field != null)
        val glass = compose.onAllNodes(hasText("⌫  Delete")).fetchSemanticsNodes().first().boundsInRoot
        assertTrue("its end in view, its start cut ($field; keys $glass)", field!!.right <= glass.right + 40f && field.left < glass.left)
        // Delete held: it deletes on, a character a repeat.
        compose.onNode(hasText("⌫  Delete") and hasClickAction()).requestFocus()
        settle(100)
        hold(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 10)
        loaded()
        assertTrue("ten characters gone (${compose.onAllNodes(hasText("ma", substring = true)).fetchSemanticsNodes().map { it.config }.size})", compose.onAllNodes(hasText("ma" + "1".repeat(20))).fetchSemanticsNodes().isNotEmpty())
    }

    @Test
    fun nowPlayingKeepsItsControlsStillAndRightFromRepeatGoesToThePlayingTrack() {
        val (graph, _) = launch(Start.HOME)
        val tracks = listOf(
            com.snacks.player.tv.api.Item(id = 911, type = "track", title = "Short", durationSeconds = 30.0),
            com.snacks.player.tv.api.Item(id = 912, type = "track", title = "A Title Long Enough To Wrap Onto A Second Line Here", durationSeconds = 30.0),
            com.snacks.player.tv.api.Item(id = 913, type = "track", title = "Third", durationSeconds = 30.0),
        )
        compose.runOnUiThread {
            graph.music.play(null, tracks, 0)
            com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.NowPlaying)
        }
        loaded()
        val play = compose.onAllNodes(isFocused()).fetchSemanticsNodes().last().boundsInRoot
        compose.runOnUiThread { graph.music.skipTo(1) }
        loaded()
        assertEquals("the controls stay with a two-line title", play, compose.onAllNodes(isFocused()).fetchSemanticsNodes().last().boundsInRoot)
        // Right along the controls to the Visualizer (the row's last), then Right: the playing track's row.
        repeat(3) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        val wholeTitle = compose.onAllNodes(isFocused()).fetchSemanticsNodes().lastOrNull()?.config?.getOrNull(com.snacks.player.tv.ui.CutFrom)
        assertTrue("on the playing track (${focusedText()}, its title cut from \"$wholeTitle\")", focusedText().contains(tracks[1].title) || wholeTitle == tracks[1].title)
        compose.runOnUiThread { graph.music.stop() }
    }

    /**
     * Now Playing's Visualizer, the controls' last button (the desktop's): its menu opens on the style in use (Fluid at
     * first) and lists the styles, then Off; a pick is kept on the TV, and focus comes back to the button.
     */
    @Test
    fun nowPlayingsVisualizerPicksAStyleKeptOnTheTv() {
        val (graph, _) = launch(Start.HOME)
        val tracks = (1..2).map { com.snacks.player.tv.api.Item(id = 950 + it, type = "track", title = "Song $it", durationSeconds = 30.0) }
        compose.runOnUiThread {
            graph.music.play(null, tracks, 0)
            com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.NowPlaying)
        }
        loaded()
        assertEquals("Fluid at first", "fluid", graph.settings.value.musicVisual)
        // Right along the controls: Next, Repeat, then the Visualizer.
        repeat(3) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on the Visualizer", "visualizer", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
        assertEquals("its menu opens on the style in use", "menu Fluid", focusLabel())
        for (label in listOf("Fluid", "Cover dust", "Silk", "Ambient cover", "Off")) {
            assertTrue("$label in the menu", compose.onAllNodes(hasText(label)).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
        }
        repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("menu Silk", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertEquals("Silk chosen", "silk", graph.settings.value.musicVisual)
        assertEquals("kept on the TV", "silk", com.snacks.player.tv.data.SettingsStore(graph.local).load().musicVisual)
        assertEquals("focus back on the Visualizer", "visualizer", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
        assertEquals("the menu opens on Silk now", "menu Silk", focusLabel())
        repeat(4) { if (focusLabel() != "menu Off") key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertEquals("Off chosen", "off", graph.settings.value.musicVisual)
        assertEquals("Off kept", "off", com.snacks.player.tv.data.SettingsStore(graph.local).load().musicVisual)
        compose.runOnUiThread { graph.music.stop() }
    }

    /**
     * Music playing keeps the TV's screen on, as a film does (the TV sleeps after its own timeout without a press); stopped,
     * the screen is the TV's again, after a few seconds' grace (a track's start buffers a moment).
     */
    @Test
    fun musicPlayingKeepsTheScreenOnAndStoppedGivesItBack() {
        val (graph, _) = launch(Start.HOME)
        fun held(view: android.view.View): Boolean =
            view.keepScreenOn || (view is android.view.ViewGroup && (0 until view.childCount).any { held(view.getChildAt(it)) })
        val window = compose.activity.window.decorView
        assertFalse("nothing playing: the TV's own timeout", held(window))
        val tracks = (1..2).map { com.snacks.player.tv.api.Item(id = 960 + it, type = "track", title = "Song $it", durationSeconds = 30.0) }
        compose.runOnUiThread {
            graph.music.play(null, tracks, 0)
            com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.NowPlaying)
        }
        settle(500)
        assertTrue("playing: the screen stays on", held(window))
        compose.runOnUiThread { graph.music.stop() }
        settle(1_000)
        assertTrue("just stopped: still on for the grace", held(window))
        settle(com.snacks.player.tv.ui.MUSIC_SCREEN_GRACE_MS + 1_000)
        assertFalse("stopped: the TV's own timeout again", held(window))
    }

    /**
     * Now Playing's queue: a row chosen while the album is paused plays that track from its start, as the desktop's queue
     * jump does (it plays).
     */
    @Test
    fun aQueueRowChosenWhilePausedPlaysThatTrack() {
        val (graph, _) = launch(Start.HOME)
        val tracks = (1..3).map { com.snacks.player.tv.api.Item(id = 930 + it, type = "track", title = "Song $it", durationSeconds = 30.0) }
        compose.runOnUiThread {
            graph.music.play(null, tracks, 0)
            com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.NowPlaying)
        }
        loaded()
        compose.runOnUiThread { graph.music.pause() }
        settle(200)
        assertTrue("paused", !graph.music.playRequested)
        // Right along the controls to the Visualizer, then Right: the playing track's row; Down twice: the third.
        repeat(4) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on Song 3 (${focusedText()})", focusedText().contains("Song 3"))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        assertEquals("Song 3 current", 2, graph.music.state.value.index)
        assertTrue("playing", graph.music.playRequested)
        compose.runOnUiThread { graph.music.stop() }
    }

    /**
     * Now Playing opened from the top bar's "Now playing" pill (on Home, a film's page, an album's page): Back comes back to
     * the pill, as Back from a page comes back to the card that opened it.
     */
    @Test
    fun backFromNowPlayingOpenedFromTheBarsPillComesBackToThePill() {
        for (start in listOf(Start.HOME, Start.FILM, Start.ALBUM)) {
            val (graph, _) = launch(start)
            val tracks = (1..2).map { com.snacks.player.tv.api.Item(id = 940 + it, type = "track", title = "Song $it", durationSeconds = 30.0) }
            compose.runOnUiThread { graph.music.play(null, tracks, 0) }
            loaded()
            val opened = screens()
            toBar()
            repeat(10) { if (focusedText() != "Now playing") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            assertEquals("$start: on the pill", "Now playing", focusedText())
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertEquals("$start: Now Playing open", com.snacks.player.tv.ui.Screen.NowPlaying, screens().last())
            back()
            loaded()
            assertEquals("$start: back where it was opened", opened, screens())
            assertEquals("$start: focus back on the pill (${focusLabel()})", "Now playing", focusedText())
            compose.runOnUiThread { graph.music.stop() }
            leave()
        }
    }

    /**
     * Play on a title's main button, then Back from the player: the button now says Resume (the title begun while the
     * player was up), and focus is back on it, never on the top bar: a film's page ("Play", then "Resume"), a show not
     * begun ("Play S1 · E1", its first episode, then "Resume S1 · E1", its next), a show at its first episode's start, and
     * Home's stage ("Play", then "Resume"). The pages each also with their new answer late (the exit's last report: focus
     * is back on the button before the page learns it is begun, and the button is relabelled under focus). Frame by frame
     * from the Back: once focus is on the main button it is on it in every frame, never a flicker elsewhere.
     */
    @Test
    fun backFromPlayingFromAMainButtonThatBecomesResumeComesBackToIt() {
        val seen = ArrayList<String>()
        fun check(where: String, start: Start, setup: AwkwardLibrary.() -> Unit, late: Long = 0L, toButton: () -> Unit = {}) {
            val library = AwkwardLibrary().apply {
                busyEveryThird = false
                setup()
            }
            launch(start, library)
            loaded()
            toButton()
            val before = focusedText()
            assertTrue("$where: on its Play (${focusedText()}, ${focusLabel()})", before.startsWith("Play"))
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertTrue("$where: it plays (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Player)
            library.pageAnswerDelayMs = late
            back()
            // Frame by frame from the Back: once focus is on the main button, it is on it in every frame after, through
            // its relabel (the late answer comes after focus is back), never a frame anywhere else.
            fun onMain(words: String) = words.startsWith("Play") || words.startsWith("Resume")
            val frames = ArrayList<String>()
            repeat(if (late > 0) 90 else 40) {
                network()
                settle(16)
                frames += if (focusInBar()) "the bar's ${focusedText()}" else focusedText()
            }
            repeat(2) { loaded() }
            val landed = frames.indexOfFirst(::onMain)
            val then = if (landed >= 0) frames.drop(landed) else emptyList()
            seen += "$where: \"$before\", then \"${focusedText()}\" (${focusLabel()}); frames from the Back ${frames.distinct()}"
            assertTrue("$where: focus back on the main button (${frames.distinct()})", landed >= 0)
            assertTrue("$where: on it in every frame after, through its relabel (${then.distinct()})", then.all(::onMain) && onMain(focusedText()))
            if (late > 0) assertTrue("$where: relabelled under focus, Play then Resume (${then.distinct()})", then.first().startsWith("Play") && then.last().startsWith("Resume"))
            assertTrue("$where: focus not in the bar (${focusedText()}, ${focusLabel()})", !focusInBar())
            assertTrue("$where: focus on the main button, now Resume (${focusedText()}, ${focusLabel()})", focusedText().startsWith("Resume"))
            library.pageAnswerDelayMs = 0L
            leave()
        }
        try {
            for (late in listOf(0L, 500L)) {
                val answer = if (late > 0) ", its page answered $late ms late" else ""
                check("a film's page$answer", Start.LONG_TITLE, { pagesShowPlayed = true }, late)
                check("a show not begun$answer", Start.SHOW, { showStart = "none" }, late)
                check("a show at its first episode's start$answer", Start.SHOW, { showStart = "first" }, late)
            }
            check("Home's stage", Start.HOME, { continueIds = listOf(2, 1, 26) }) {
                repeat(3) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                key(AndroidKeyEvent.KEYCODE_DPAD_UP, 600)
                repeat(3) { if (!focusedText().startsWith("Play") && !focusedText().startsWith("Resume")) key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
            }
        } finally {
            println("Play, then Back: $seen")
        }
    }

    /**
     * The TV's repro, exactly: a fully watched show's page, Play S1 · E1, the episode plays until Up Next's card is up,
     * then Back (the card goes) and Back (the player goes). The page's main button changed while the player was up (its
     * first episode again, then that episode under way): focus is back on it, now Resume, and on it in every frame from
     * the second Back on, never the top bar.
     */
    @Test
    fun backTwiceFromAnEpisodesUpNextToAWatchedShowKeepsFocusOnItsMainButton() {
        val library = AwkwardLibrary().apply {
            chainOn = true
            busyEveryThird = false
            directFile = media("srt-40s.mkv")
            episodesDirect = true
            showStart = "watched"
        }
        launch(Start.SHOW, library)
        loaded()
        val before = focusedText()
        assertTrue("the page's Play S1 · E1, the show all watched (${focusedText()}, ${focusLabel()})", before.startsWith("Play S1 · E1"))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("the first episode plays (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Player)
        var waited = 0
        while (playerModel()?.state?.value?.countdown == null && waited++ < 1700) {
            settle(16)
            if (waited % 6 == 0) network()
        }
        assertTrue("Up Next's card up (${playerModel()?.state?.value?.countdown})", playerModel()?.state?.value?.countdown != null)
        settle(300)
        back()
        repeat(2) { loaded() }
        assertTrue("the first Back puts the card away; the player stays (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Player)
        back()
        fun onMain(words: String) = words.startsWith("Play") || words.startsWith("Resume")
        val frames = ArrayList<String>()
        repeat(120) {
            network()
            settle(16)
            frames += if (focusInBar()) "the bar's ${focusedText()}" else focusedText()
        }
        repeat(2) { loaded() }
        println("Back twice from Up Next to a watched show's page: \"$before\", then ${frames.distinct()}, at last \"${focusedText()}\" (${focusLabel()})")
        assertTrue("the show's page (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
        val landed = frames.indexOfFirst(::onMain)
        assertTrue("focus back on the main button (${frames.distinct()})", landed >= 0)
        assertTrue("on it in every frame after, through its change (${frames.drop(landed).distinct()})", frames.drop(landed).all(::onMain))
        assertTrue("at last on it, now Resume S1 · E1 (${focusedText()})", focusedText().startsWith("Resume S1 · E1") && !focusInBar())
    }

    /**
     * Back from a video started on a show's page comes back to the page's Play button whatever the top bar did meanwhile:
     * an album loaded and paused (the bar's "Now playing" pill shows) is released as the video starts, so the pill goes;
     * and the other way, no album as the video starts, one started meanwhile, so the pill comes.
     */
    @Test
    fun backFromAVideoComesBackToThePagesPlayWhetherTheBarsPillWentOrCame() {
        val tracks = (1..2).map { com.snacks.player.tv.api.Item(id = 950 + it, type = "track", title = "Song $it", durationSeconds = 30.0) }
        for (loadedBefore in listOf(false, true)) {
            val what = (if (loadedBefore) "an album paused, released by the video" else "an album started during the video")
            val (graph, _) = launch(Start.SHOW)
            if (loadedBefore) {
                compose.runOnUiThread { graph.music.play(null, tracks, 0) }
                loaded()
                compose.runOnUiThread { graph.music.pause() }
                loaded()
                assertTrue("$what: the pill shows", compose.onAllNodes(hasText("Now playing")).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
            }
            val play = focusedText()
            assertTrue("$what: on the page's Play (${focusedText()}, ${focusLabel()})", play.contains("S1"))
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertTrue("$what: the video plays (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Player)
            if (loadedBefore) {
                assertTrue("$what: the album released", !graph.music.state.value.active)
            } else {
                compose.runOnUiThread { graph.music.play(null, tracks, 0) }
                loaded()
                compose.runOnUiThread { graph.music.pause() }
                loaded()
            }
            back()
            repeat(2) { loaded() }
            assertTrue("$what: the show's page (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
            assertEquals("$what: the pill ${if (loadedBefore) "gone" else "there"}", !loadedBefore, compose.onAllNodes(hasText("Now playing")).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
            assertTrue("$what: focus back on the page's Play (${focusedText()}, ${focusLabel()}; before: $play)", focusedText().contains("S1 · E") && !focusInBar())
            compose.runOnUiThread { graph.music.stop() }
            leave()
        }
    }

    @Test
    fun cancelOnThePickerOpenedFromSettingsComesBackToItsSwitchProfileRow() {
        val (graph, _) = launch(Start.HOME, household = true) { runBlocking { it.auth.activate(1, null) } }
        assertEquals("Adult is watching", 1, graph.auth.state.value.active?.id)
        compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Settings) }
        loaded()
        // Settings opens on Profile (as the desktop's); Right to its rows, on Switch profile, its first control.
        assertTrue("on Profile (${focusedText()})", focusedText().contains("Profile"))
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        repeat(3) { if (!focusedText().contains("Switch profile")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on Switch profile (${focusedText()})", focusedText().contains("Switch profile"))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("the picker", graph.auth.state.value.active == null)
        compose.onNode(hasText("Cancel") and hasClickAction()).requestFocus()
        settle(200)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertEquals("Adult again", 1, graph.auth.state.value.active?.id)
        assertEquals("back on Settings", listOf(com.snacks.player.tv.ui.Screen.Home, com.snacks.player.tv.ui.Screen.Settings), screens())
        assertTrue("its Profile section (${focusedText()})", compose.onAllNodes(hasText("Watching as", substring = true)).fetchSemanticsNodes().isNotEmpty())
        assertTrue("focus on Switch profile (${focusedText()})", focusedText().contains("Switch profile"))
    }

    @Test
    fun theServersLaterStateWinsOverAChangeMadeOnTheTv() {
        val library = AwkwardLibrary()
        val (graph, _) = launch(Start.HOME, library)
        toBar()
        repeat(6) { if (focusedText() != "My List") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        val id = (screens().last() as com.snacks.player.tv.ui.Screen.Detail).itemId
        val title = mapOf(1 to "Dune: Part Two", 2 to library.longTitle, 20 to "Severance").getValue(id)
        // Taken off My List on the TV.
        repeat(5) { if (focusLabel() != "My List") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        back()
        loaded()
        assertTrue("off the grid", compose.onAllNodes(hasText(title)).fetchSemanticsNodes().isEmpty())
        // Then put back on it by the server (another device), and Home reloads (as after a playback).
        library.myList += id
        compose.runOnUiThread { graph.stateChanges.touch() }
        loaded()
        assertTrue("the server's state wins after the reload", compose.onAllNodes(hasText(title)).fetchSemanticsNodes().isNotEmpty())
        // Another title changed on the TV: the old answer about the first one is not applied again.
        val other = listOf(1, 2, 20).first { it != id }
        compose.runOnUiThread { graph.stateChanges.note(listOf(com.snacks.player.tv.api.ChangedState(other, com.snacks.player.tv.api.UserState(inMyList = false)))) }
        settle(200)
        assertTrue("still listed: $title", compose.onAllNodes(hasText(title)).fetchSemanticsNodes().isNotEmpty())
    }

    @Test
    fun backFromPlayingAContinueCardShowsThatCardInItsSlot() {
        launch(Start.HOME)
        // The second card of Continue watching (Dune); after its playback the row comes back with it first.
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("it plays (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Player)
        back()
        repeat(3) { loaded() }
        val card = compose.onAllNodes(isFocused()).fetchSemanticsNodes().last().boundsInRoot
        val screen = compose.onAllNodes(isRoot())[0].fetchSemanticsNode().boundsInRoot
        assertTrue("the focused card is fully on screen ($card in $screen)", card.left >= screen.left && card.right <= screen.right)
    }

    @Test
    fun theAccountMenuAndExitLeaveTheStageAsItWas() {
        launch(Start.HOME)
        toBar()
        assertTrue("in the bar (${focusedText()})", focusInBar())
        val rowsTop = compose.onNodeWithTagIn("home-rows").top
        assertTrue("the stage's buttons show", compose.onAllNodes(hasTestTag("home-actions")).fetchSemanticsNodes().isNotEmpty())
        // "Exit Snacks?" (Back from the top of Home), then Cancel.
        back()
        settle(600)
        assertTrue("Exit asks", compose.onAllNodes(hasTestTag("exit-dialog")).fetchSemanticsNodes().isNotEmpty())
        assertTrue("the stage's buttons stay", compose.onAllNodes(hasTestTag("home-actions")).fetchSemanticsNodes().isNotEmpty())
        assertEquals("the rows stay", rowsTop, compose.onNodeWithTagIn("home-rows").top, 0.5f)
        back()
        settle(600)
        // The account menu, from the avatar at the bar's end.
        repeat(8) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertTrue("on the avatar (${focusLabel()}, ${focusedText()})", focusInBar())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
        assertTrue("the account menu shows (${focusLabel()})", compose.onAllNodes(hasTestTag("account-menu")).fetchSemanticsNodes().isNotEmpty())
        assertTrue("the stage's buttons stay", compose.onAllNodes(hasTestTag("home-actions")).fetchSemanticsNodes().isNotEmpty())
        assertEquals("the rows stay", rowsTop, compose.onNodeWithTagIn("home-rows").top, 0.5f)
    }

    /**
     * Settings opens on Profile, as the desktop's settings do (their first section): focus on its item, its rows shown.
     * Right goes to Switch profile, the section's first control: "Watching as" above it is shown, not a control (the
     * desktop shows the name as text). Up from the top of Settings (Profile's item, Switch profile) goes to the avatar,
     * Settings' own place in the bar; Down comes back to where it left.
     */
    @Test
    fun settingsOpensOnProfileWithWatchingAsShownAndUpFromItsTopGoesToTheAvatar() {
        launch(Start.HOME)
        compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Settings) }
        loaded()
        assertEquals("on Profile's item", "nav Profile", focusLabel())
        assertTrue("Profile's rows shown", compose.onAllNodes(hasText("Watching as", substring = true)).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        assertTrue("Up from Profile's item: the avatar (${focusedText()}, ${focusLabel()})", onAvatar())
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertEquals("Down: back on Profile's item", "nav Profile", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        assertTrue("Right: Switch profile, the first control (${focusedText()})", focusedText().contains("Switch profile"))
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        assertTrue("Up from Switch profile: past Watching as, to the avatar (${focusedText()}, ${focusLabel()})", onAvatar())
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertTrue("Down: back on Switch profile (${focusedText()})", focusedText().contains("Switch profile"))
        // Watching as is never focused, whichever way focus comes (a request for it is refused).
        runCatching { compose.onAllNodes(hasText("Watching as", substring = true) and hasClickAction()).onFirst().requestFocus() }
        settle(300)
        assertTrue("Watching as takes no focus", compose.onAllNodes(isFocused() and hasText("Watching as", substring = true)).fetchSemanticsNodes(atLeastOneRootRequired = false).isEmpty())
    }

    /**
     * Settings › Interface › Text size: chosen in its menu (Large, Small, Medium again), each at once: the words on screen
     * grow or shrink (the row's own name with them), focus is back on the row, and the choice is kept.
     */
    @Test
    fun theTextSizeChangesAtOnceWithFocusStayingOnItsRow() {
        val (graph, _) = launch(Start.HOME)
        compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Settings) }
        loaded()
        repeat(4) { if (focusLabel() != "nav Interface") key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("on Interface", "nav Interface", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        assertTrue("on Text size (${focusedText()})", focusedText().contains("Text size"))
        fun nameHeight() = compose.onAllNodes(hasText("Text size"), useUnmergedTree = true).fetchSemanticsNodes().first().boundsInRoot.height
        val heights = LinkedHashMap<String, Float>()
        heights[graph.settings.value.textSize] = nameHeight()
        for (expected in listOf("large", "small", "medium")) {
            val label = expected.replaceFirstChar { it.uppercase() }
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
            repeat(3) { if (focusLabel() != "menu $label") key(AndroidKeyEvent.KEYCODE_DPAD_UP) }
            repeat(3) { if (focusLabel() != "menu $label") key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            assertEquals("on $label in the menu", "menu $label", focusLabel())
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertEquals("chosen: $expected", expected, graph.settings.value.textSize)
            assertTrue("$expected: focus stays on the row (${focusedText()})", focusedText().contains("Text size") && !focusInBar())
            heights[expected] = nameHeight()
        }
        println("Text size: the row's name ${heights.entries.joinToString { "${it.key} ${it.value} px" }}")
        assertTrue("the words grow with the size ($heights)", heights.getValue("small") < heights.getValue("medium") && heights.getValue("medium") < heights.getValue("large"))
        assertEquals("kept on the TV", "medium", com.snacks.player.tv.data.SettingsStore(graph.local).load().textSize)
    }

    /**
     * Switch profile from the account menu, then Cancel on the picker (Back): the screen it was opened from comes back
     * (Home, Settings, a title page), focus on the avatar the menu hung from.
     */
    @Test
    fun cancelOnThePickerOpenedFromTheAccountMenuComesBackToTheAvatar() {
        for (where in listOf("Home", "Settings", "a title page")) {
            val (graph, _) = launch(if (where == "a title page") Start.FILM else Start.HOME, household = true) { runBlocking { it.auth.activate(1, null) } }
            if (where == "Settings") compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Settings) }
            loaded()
            val opened = screens()
            toBar()
            repeat(12) { if (!onAvatar()) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            assertTrue("$where: on the avatar (${focusedText()}, ${focusLabel()})", onAvatar())
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
            assertTrue("$where: the account menu", compose.onAllNodes(hasTestTag("account-menu")).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
            repeat(4) { if (!focusedText().contains("Switch profile")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            assertTrue("$where: on Switch profile (${focusedText()})", focusedText().contains("Switch profile"))
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertTrue("$where: the picker", graph.auth.state.value.active == null)
            back()
            repeat(2) { loaded() }
            assertEquals("$where: Adult again", 1, graph.auth.state.value.active?.id)
            assertEquals("$where: the screen it was opened from", opened, screens())
            assertTrue("$where: focus on the avatar (${focusedText()}, ${focusLabel()})", onAvatar())
            leave()
        }
    }

    /**
     * The account menu opened over a tab or a page (Movies filtered, and scrolled down; TV Shows; Music's Albums and
     * Artists; My List; Search with its results, and scrolled down; a title page; Settings on a section of its own),
     * Switch profile, then the picker's Cancel, and again its Back: each time the tab or page it was opened from comes
     * back as it was (its section, filters and query, and every word on it where it was: as far scrolled), focus on the
     * avatar the menu hung from.
     */
    @Test
    fun thePickerFromAnAccountMenuCancelledOrBackedReturnsToTheTabOrPageAsItWas() {
        // The place: the screens, Home's tab, section and filters (Home on top), Search's query (Search on top), and every word
        // on screen under [tag] where it is.
        fun shown(tag: String?): String {
            val top = screens().lastOrNull()
            val home = if (top == com.snacks.player.tv.ui.Screen.Home) homeModel()?.state?.value else null
            val search = if (top == com.snacks.player.tv.ui.Screen.Search) searchModel()?.state?.value else null
            val tall = compose.onAllNodes(isRoot()).fetchSemanticsNodes().maxOf { it.boundsInRoot.bottom }
            val words = tag?.let { under ->
                compose.onAllNodes(androidx.compose.ui.test.SemanticsMatcher.keyIsDefined(SemanticsProperties.Text) and hasAnyAncestor(hasTestTag(under)), useUnmergedTree = true)
                    .fetchSemanticsNodes(atLeastOneRootRequired = false)
                    .filter { it.layoutInfo.isPlaced && it.boundsInRoot.bottom > 0f && it.boundsInRoot.top < tall }
                    .map { node -> "${node.config[SemanticsProperties.Text].joinToString { it.text }}@${node.boundsInRoot.left.toInt()},${node.boundsInRoot.top.toInt()}" }
            }
            return "${screens()} | ${home?.tab} ${home?.musicType} ${home?.filters} | “${search?.query}” | ${words?.size} words: $words"
        }
        // Focus asked for on the avatar where the page is (no key moving the page back to its top first).
        fun avatarAsked() {
            val bar = compose.onAllNodes(hasClickAction() and hasAnyAncestor(hasTestTag("top-bar")), useUnmergedTree = true)
            val last = bar.fetchSemanticsNodes().withIndex().maxByOrNull { it.value.boundsInRoot.right }!!.index
            bar[last].requestFocus()
            settle(400)
        }
        fun toAvatar() {
            repeat(10) { if (!focusInBar()) key(AndroidKeyEvent.KEYCODE_DPAD_UP) }
            repeat(12) { if (!onAvatar()) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        }
        fun tabOf(name: String) {
            toBar()
            repeat(6) { if (focusedText() != name) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            assertEquals("on $name", name, focusedText())
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
        }
        fun inResults() = compose.onAllNodes(isFocused() and hasAnyAncestor(hasTestTag("search-results")), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        // Words drawn on the screen (placed, within it).
        fun placedOnScreen(words: String): Boolean {
            val tall = compose.onAllNodes(isRoot()).fetchSemanticsNodes().maxOf { it.boundsInRoot.bottom }
            return compose.onAllNodes(hasText(words), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false)
                .any { it.layoutInfo.isPlaced && it.boundsInRoot.bottom > 0f && it.boundsInRoot.top < tall }
        }
        val places = ArrayList<String>()
        fun place(where: String, start: Start, tag: String?, after: () -> Unit = {}, setUp: (AppGraph) -> Unit) {
            val (graph, _) = launch(start, household = true) { runBlocking { it.auth.activate(1, null) } }
            loaded()
            setUp(graph)
            assertTrue("$where: on the avatar (${focusedText()}, ${focusLabel()})", onAvatar())
            val was = shown(tag)
            places += "$where: $was"
            for (how in listOf("Cancel", "Back")) {
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
                assertTrue("$where, $how: the account menu", compose.onAllNodes(hasTestTag("account-menu")).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
                repeat(4) { if (!focusedText().contains("Switch profile")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                assertTrue("$where, $how: on Switch profile (${focusedText()})", focusedText().contains("Switch profile"))
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                loaded()
                assertTrue("$where, $how: the picker", graph.auth.state.value.active == null)
                if (how == "Cancel") {
                    compose.onNode(hasText("Cancel") and hasClickAction()).requestFocus()
                    settle(300)
                    key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                } else {
                    back()
                }
                repeat(2) { loaded() }
                assertEquals("$where, $how: Adult again", 1, graph.auth.state.value.active?.id)
                assertEquals("$where, $how: as it was", was, shown(tag))
                assertTrue("$where, $how: focus on the avatar (${focusedText()}, ${focusLabel()})", onAvatar())
            }
            after()
            leave()
        }
        place("Movies, filtered", Start.HOME, "library-grid") {
            tabOf("Movies")
            compose.runOnUiThread { homeModel()!!.applyFilters(com.snacks.player.tv.data.LibraryFilters(sort = "added", watched = "true")) }
            loaded()
            // Down the grid and back up to the bar, as one does.
            repeat(3) { if (!onGridCard()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            repeat(3) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            toAvatar()
        }
        place("Movies, scrolled down", Start.HOME, "library-grid") {
            tabOf("Movies")
            repeat(3) { if (!onGridCard()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            repeat(5) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            avatarAsked()
            val first = homeModel()!!.state.value.library.first().title.orEmpty()
            assertTrue("Movies scrolled down: its first card ($first) off the screen", first.isNotEmpty() && !placedOnScreen(first))
        }
        // Past the grid's first page (120 titles): the pages down to that line asked for again.
        place("Movies, scrolled past its first page", Start.HOME, "library-grid") {
            tabOf("Movies")
            repeat(3) { if (!onGridCard()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            repeat(21) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            loaded()
            avatarAsked()
            val shownFrom = homeModel()!!.state.value.library.getOrNull(120)?.title.orEmpty()
            assertTrue("Movies past its first page: a title of its second page ($shownFrom) on the screen", shownFrom.isNotEmpty() && placedOnScreen(shownFrom))
        }
        // A title page over Movies, the account menu opened on it: after the picker's Cancel (and its Back), Back (the
        // page's, a plain step back) finds Movies under it as it was: its filters and the same titles on the screen. (Search
        // and Settings are not so: Back from their top goes to Home's own tab by design, with or without the picker.)
        val landings = ArrayList<String>()
        var under = ""
        fun titlesOnly(place: String) = place.replace(Regex("@-?\\d+,-?\\d+"), "")
        place("Movies filtered, a title page over it", Start.HOME, null, after = {
            back()
            loaded()
            assertEquals("Back to Home's Movies as it was", titlesOnly(under), titlesOnly(shown("library-grid")))
            landings += "a title page over Movies, then Back: focus on ${focusedText()} (${focusLabel()})"
        }) {
            tabOf("Movies")
            compose.runOnUiThread { homeModel()!!.applyFilters(com.snacks.player.tv.data.LibraryFilters(sort = "added", watched = "true")) }
            loaded()
            repeat(3) { if (!onGridCard()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            under = shown("library-grid")
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertTrue("a title page (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
            toAvatar()
        }
        println("Back to Home after the picker: ${landings.joinToString("; ")}")
        place("TV Shows", Start.HOME, "library-grid") { tabOf("TV Shows"); toAvatar() }
        place("Music's Albums", Start.HOME, "library-grid") { tabOf("Music"); toAvatar() }
        place("Music's Artists", Start.HOME, "library-grid") {
            tabOf("Music")
            compose.runOnUiThread { homeModel()!!.selectMusic("artist") }
            loaded()
            toAvatar()
        }
        place("My List", Start.HOME, "library-grid") { tabOf("My List"); toAvatar() }
        place("Search", Start.SEARCH, "search-results") {
            compose.runOnUiThread { searchModel()!!.type("ma") }
            loaded()
            toAvatar()
        }
        place("Search, its results scrolled down", Start.SEARCH, "search-results") {
            compose.runOnUiThread { searchModel()!!.type("ma") }
            loaded()
            repeat(8) { if (!inResults()) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            assertTrue("in the results (${focusedText()})", inResults())
            repeat(4) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            avatarAsked()
            val first = searchModel()!!.state.value.groups.first().items.first().title.orEmpty()
            assertTrue("the results scrolled down: the first ($first) off the screen", first.isNotEmpty() && !placedOnScreen(first))
        }
        place("a title page", Start.FILM, null) { toAvatar() }
        place("Settings, on Interface", Start.SETTINGS, "settings-rows") {
            compose.onNode(hasText("Interface") and hasClickAction()).requestFocus()
            settle(400)
            // Into its rows, then up to the bar (the section stays).
            key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
            toAvatar()
            assertTrue("on Interface (${shown("settings-rows")})", shown("settings-rows").contains("Text size"))
        }
        println("Account menu places:\n${places.joinToString("\n")}")
    }

    /** Search's view model (the topmost Search on the stack). */
    private fun searchModel(): com.snacks.player.tv.ui.search.SearchViewModel? {
        val stack = com.snacks.player.tv.ui.NavigatorProbe.current?.stack ?: return null
        return stack.asReversed().firstNotNullOfOrNull { entry ->
            val store = entry.viewModelStore
            store.keys().mapNotNull { store[it] as? com.snacks.player.tv.ui.search.SearchViewModel }.firstOrNull()
        }
    }

    /** Focus on the bar's avatar (its last control, at its end). */
    private fun onAvatar(): Boolean {
        val focused = compose.onAllNodes(isFocused() and hasAnyAncestor(hasTestTag("top-bar")), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).lastOrNull() ?: return false
        val last = compose.onAllNodes(hasClickAction() and hasAnyAncestor(hasTestTag("top-bar")), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false)
            .maxByOrNull { it.boundsInRoot.right } ?: return false
        return last.boundsInRoot.contains(focused.boundsInRoot.center)
    }

    /**
     * A key pressed while focus is briefly where no key can act: a sort chosen and a filter chosen (Movies asked again from
     * its start, its first page answered 150 ms late as the TV's server did), a menu's window easing out (Back on a card's
     * quick menu), a page opening (Select on a grid card), a page coming back (Back to the grid card). Pressed 0, 16, 50, 60,
     * 87, 100, 150 and 158 ms after the press that began it (the TV lost a key after a sort or filter up to 60 ms, applied
     * one from 87 and 158 ms), the key must land where a slow one lands. None is lost.
     */
    @Test
    fun aKeyWhileFocusIsOnItsWayActsAsASlowOne() {
        // (A fresh library each round: its Continue watching row turns with each Home asked for.)
        var library = AwkwardLibrary()
        fun toMovies() {
            toBar()
            repeat(6) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
        }
        // From Movies' tab down to its chips, then along them to the one whose name starts with [name]; its menu opened and
        // its option [option] focused.
        fun toOption(name: String, option: String) {
            toMovies()
            repeat(3) { if (!onChips()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            repeat(8) { if (!focusLabel().startsWith(name)) key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
            repeat(8) { if (!focusLabel().startsWith(name)) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            assertTrue("on the $name chip (${focusLabel()})", focusLabel().startsWith(name))
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
            repeat(8) { if (!focusLabel().contains(option)) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            assertTrue("on $option in its menu (${focusLabel()})", focusLabel().contains(option))
            library.gridAnswerDelayMs = 150
        }
        fun gridCard(index: Int) {
            toMovies()
            repeat(3) { if (!onGridCard()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            repeat(6) { if (gridIndex() != index) key(if (gridIndex() > index) AndroidKeyEvent.KEYCODE_DPAD_LEFT else AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            assertEquals("on the grid's card $index", index, gridIndex())
        }
        fun landed() = "${focusLabel()}${if (onGridCard()) " (grid card ${gridIndex()})" else ""} on ${screens().last()::class.simpleName}"
        class Moment(val name: String, val key: Int, val setUp: () -> Unit, val begin: () -> Unit)
        val moments = listOf(
            Moment("a sort chosen, then Down", AndroidKeyEvent.KEYCODE_DPAD_DOWN, { toOption("Title", "Recently added") }) { tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER) },
            Moment("the Watched filter chosen, then Down", AndroidKeyEvent.KEYCODE_DPAD_DOWN, { toOption("Watched", "Unwatched") }) { tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER) },
            Moment("Back on a card's quick menu, then Right", AndroidKeyEvent.KEYCODE_DPAD_RIGHT, {
                repeat(4) { if (!focusLabel().startsWith("card Continue Watching #0")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
                assertTrue("on the first Continue watching card (${focusLabel()})", focusLabel().startsWith("card Continue Watching #0"))
                hold(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 12)
                settle(600)
                assertTrue("the quick menu open", compose.onAllNodes(isFocused() and hasAnyAncestor(isPopup()), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
            }) { back() },
            Moment("a grid card's page opening, then Right", AndroidKeyEvent.KEYCODE_DPAD_RIGHT, { gridCard(0) }) { tap(AndroidKeyEvent.KEYCODE_DPAD_CENTER) },
            Moment("Back to the grid card, then Right", AndroidKeyEvent.KEYCODE_DPAD_RIGHT, {
                gridCard(1)
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                loaded()
                assertTrue("its page (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
            }) { back() },
        )
        fun round(moment: Moment, gap: Long): String {
            library = AwkwardLibrary()
            launch(Start.HOME, library)
            moment.setUp()
            moment.begin()
            var waited = 0L
            while (waited < gap) {
                network()
                settle(minOf(16L, gap - waited))
                waited += 16
            }
            tap(moment.key)
            movesDone()
            settle(1500)
            val at = landed()
            leave()
            return at
        }
        val seen = ArrayList<String>()
        val faults = ArrayList<String>()
        for (moment in moments) {
            val slow = round(moment, 1500)
            val fast = listOf(0L, 16L, 50L, 60L, 87L, 100L, 150L, 158L).associateWith { round(moment, it) }
            seen += "${moment.name}: slow $slow; ${fast.entries.joinToString { "${it.key} ms ${it.value}" }}"
            fast.forEach { (gap, at) -> if (at != slow) faults += "${moment.name}, $gap ms: $at, not as slow ($slow)" }
        }
        println("A key while focus is on its way:\n${seen.joinToString("\n")}")
        assertTrue("keys lost or gone elsewhere:\n${faults.joinToString("\n")}", faults.isEmpty())
    }

    @Test
    fun cancelOnTheProfilePickerReturnsToTheScreenThatOpenedIt() {
        val (graph, _) = launch(Start.SETTINGS)
        compose.onNode(hasText("Profile") and hasClickAction()).requestFocus()
        settle(300)
        compose.onNode(hasText("Switch profile", substring = true) and hasClickAction()).requestFocus()
        settle(300)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("the profile picker shows", graph.auth.state.value.active == null)
        compose.onNode(hasText("Cancel") and hasClickAction()).requestFocus()
        settle(300)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertEquals("back on Settings", listOf(com.snacks.player.tv.ui.Screen.Home, com.snacks.player.tv.ui.Screen.Settings), screens())
    }

    @Test
    fun backFromAPageTheStageOpenedReturnsToItsButton() {
        launch(Start.HOME)
        toBar()
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        assertEquals("on Details", "Details", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        assertTrue("a title page (${screens()})", screens().last() is com.snacks.player.tv.ui.Screen.Detail)
        back()
        loaded()
        assertEquals("Back comes to Details", "Details", focusedText())
        // Play (Resume) the same way, from the player.
        key(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
        val play = focusedText()
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        loaded()
        back()
        loaded()
        assertEquals("Back comes to the stage's Play", play, focusedText())
    }

    @Test
    fun aPinLockedProfileShowsNothingOfItsOwnUntilItsPinIsEntered() {
        // Back with nothing of the app's left to take it leaves the app (the dispatcher's fallback finishes the activity):
        // counted here instead, and added before any of the app's own Back handlers so each of those comes first.
        val left = intArrayOf(0)
        compose.runOnUiThread { compose.activity.onBackPressedDispatcher.addCallback(object : androidx.activity.OnBackPressedCallback(true) { override fun handleOnBackPressed() { left[0]++ } }) }
        val paths = PinLock.values().map { lock -> pinLockPaths(lock, left) }
        println("PIN paths:\n" + paths.joinToString("\n"))
    }

    /**
     * How a PIN profile (Kid) is locked: its token ends while nothing plays (on a title page, or in the player with nothing
     * playing, as when paused), the server refuses it (on Settings, or in the player), or Switch profile; [backWithIt]:
     * Back pressed in the same moment.
     */
    private enum class PinLock(val start: Start, val idle: Boolean, val player: Boolean, val backWithIt: Boolean) {
        IDLE_ON_A_TITLE_PAGE(Start.FILM, idle = true, player = false, backWithIt = true),
        IDLE_IN_THE_PAUSED_PLAYER(Start.FILM, idle = true, player = true, backWithIt = true),
        TOKEN_REFUSED_ON_SETTINGS(Start.HOME, idle = false, player = false, backWithIt = true),
        TOKEN_REFUSED_IN_THE_PLAYER(Start.FILM, idle = false, player = true, backWithIt = false),
        SWITCH_PROFILE(Start.HOME, idle = false, player = false, backWithIt = true),
    }

    /** Kid locked by [lock]; every Back and Cancel on the picker and the PIN pad after it; then the PIN (or Adult). What each step did. */
    private fun pinLockPaths(lock: PinLock, left: IntArray): String {
        val lifetime = if (lock.idle) IDLE_TOKEN_MS else 12 * 3_600_000L
        val (graph, fake) = launch(lock.start, household = true, server = { it.tokenLifetimeMs = lifetime }) { runBlocking { it.auth.activate(2, "1234") } }
        val ends = fake.clock + lifetime
        val log = arrayListOf("$lock:")
        assertEquals("$lock: Kid is watching", 2, graph.auth.state.value.active?.id)
        if (lock.player) {
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertTrue("$lock: the film's player (${screens()})", screens().lastOrNull() is com.snacks.player.tv.ui.Screen.Player)
        } else if (lock.start == Start.HOME) {
            compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Settings) }
            loaded()
        }
        val before = screens()
        val tagsBefore = kidTags()
        // Kid's screens' view models (the player's among them): all released by the lock.
        val stores = com.snacks.player.tv.ui.NavigatorProbe.current!!.stack.map { it.screen to it.viewModelStore }
        val models = stores.associate { (screen, store) -> screen to keysOf(store) }
        assertTrue("$lock: Kid's screens hold view models (${models})", models.values.any { it.isNotEmpty() })
        if (lock.idle && lock.player) assertTrue("$lock: nothing plays", !graph.auth.playbackActive)
        fun locked(step: String) {
            settle(100)
            assertTrue("$lock, $step: no profile active", graph.auth.state.value.active == null)
            assertTrue("$lock, $step: none of Kid's screens (${screens()})", com.snacks.player.tv.ui.NavigatorProbe.current == null)
            assertTrue("$lock, $step: nothing of Kid's (${kidTags()})", kidTags().isEmpty())
        }
        fun padShows() = compose.onAllNodes(hasText("Enter your PIN")).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        var reopened = false
        fun step(name: String, presses: () -> Unit) {
            val was = left[0]
            presses()
            locked(name)
            val leftApp = left[0] > was
            var note = if (leftApp) ", Back left the app ${left[0] - was}x" else ""
            if (leftApp && !reopened) {
                reopened = true
                note += "; reopened: ${reopen(graph, lock)}"
            }
            log += "  $name -> ${if (padShows()) "the PIN pad" else "the picker"}$note"
        }
        // The lock, and Back in the same moment (before the next frame: Kid's screens are still composed).
        if (lock.idle) while (System.currentTimeMillis() <= ends && graph.auth.state.value.active != null) settle(50)
        var gap = false
        var afterGap = before
        val leftBefore = left[0]
        compose.runOnUiThread {
            when {
                lock.idle -> runBlocking { runCatching { graph.auth.accessToken() } }
                lock == PinLock.SWITCH_PROFILE -> graph.auth.leaveProfile()
                else -> runBlocking { graph.auth.currentAccessToken()?.let { graph.auth.recover(it) } }
            }
            gap = com.snacks.player.tv.ui.NavigatorProbe.current != null
            if (lock.backWithIt) {
                back()
                if (gap) afterGap = screens()
            }
        }
        // Frame by frame: nothing of Kid's that was not already showing appears while Kid's screens go, and they are
        // gone by the second frame.
        var goneAt = -1
        repeat(30) { frame ->
            settle(16)
            val shown = kidTags() - tagsBefore
            assertTrue("$lock: frame $frame after the lock shows $shown of Kid's (${screens()})", shown.isEmpty())
            if (goneAt < 0 && com.snacks.player.tv.ui.NavigatorProbe.current == null && kidTags().isEmpty()) goneAt = frame
        }
        assertTrue("$lock: Kid's screens gone by the second frame (frame $goneAt)", goneAt in 0..1)
        locked("Back during the lock")
        val kept = stores.filter { (_, store) -> keysOf(store).isNotEmpty() }.map { it.first }
        assertTrue("$lock: every view model of Kid's screens released (kept: $kept)", kept.isEmpty())
        // The server's clock moves on (it stands still otherwise): a token minted from here lasts the usual time.
        fake.clock = System.currentTimeMillis()
        fake.tokenLifetimeMs = 12 * 3_600_000L
        log += (if (lock.backWithIt) "  the lock with Back in the same frame -> the picker" else "  the lock -> the picker") + when {
            !lock.backWithIt -> ""
            !gap -> " (the lock came first: that Back met the picker${if (left[0] > leftBefore) " and left the app" else ""})"
            afterGap != before -> " (that Back reached Kid's screens before they went, unseen: ${before.map { it.javaClass.simpleName }} -> ${afterGap.map { it.javaClass.simpleName }})"
            else -> " (that Back reached Kid's screen before it went, unseen; the stack unchanged)"
        } + "; Kid's screens gone at frame $goneAt, all their view models released (${models.filterValues { it.isNotEmpty() }.keys.joinToString { it.javaClass.simpleName }})"
        loaded()
        step("the picker") {}
        step("Back on the picker") { back() }
        step("a double Back on the picker") { back(); settle(50); back() }
        step("a held Back on the picker") { heldBack() }
        step("Back five times on the picker") { repeat(5) { back(); settle(30) } }
        // Cancel: Kid's PIN is asked; Back on the pad, double and held, comes back to the picker.
        fun cancel() {
            compose.onNode(hasText("Cancel") and hasClickAction()).requestFocus()
            settle(200)
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
        }
        step("Cancel") { cancel() }
        assertTrue("$lock: Cancel asks Kid's PIN", padShows())
        step("Back on the PIN pad") { back() }
        assertTrue("$lock: Back on the pad: the picker", !padShows())
        step("Cancel, a double Back on the PIN pad") { cancel(); back(); settle(50); back() }
        step("Cancel, a held Back on the PIN pad") { cancel(); heldBack() }
        step("Cancel, Back five times on the PIN pad") { cancel(); repeat(5) { back(); settle(30) } }
        // The pad's arrow (an icon): from the 1 key, Down three times and Right twice, as on the remote.
        fun submit() {
            compose.onNode(hasText("1") and hasClickAction()).requestFocus()
            settle(200)
            repeat(3) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 100) }
            repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 100) }
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
        }
        step("Cancel, a wrong PIN") { cancel(); repeat(4) { key(AndroidKeyEvent.KEYCODE_0, 100) }; submit() }
        assertTrue("$lock: a wrong PIN: the pad stays", padShows())
        step("a wrong PIN, then Back") { back() }
        if (lock == PinLock.SWITCH_PROFILE) {
            // Another profile: none of Kid's screens; then Kid again from the picker.
            compose.onNode(hasText("A") and hasClickAction()).requestFocus()
            settle(200)
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertEquals("$lock: Adult", 1, graph.auth.state.value.active?.id)
            assertEquals("$lock: Adult has none of Kid's screens", listOf(com.snacks.player.tv.ui.Screen.Home), screens())
            log += "  Adult picked -> Adult's Home only"
            compose.runOnUiThread { graph.auth.leaveProfile() }
            loaded()
            compose.onNode(hasText("K") and hasClickAction()).requestFocus()
            settle(200)
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            assertTrue("$lock: Kid's tile asks the PIN", padShows())
        } else {
            cancel()
        }
        "1234".forEach { key(AndroidKeyEvent.KEYCODE_0 + (it - '0'), 100) }
        submit()
        assertEquals("$lock: Kid with the PIN", 2, graph.auth.state.value.active?.id)
        val expected = if (lock == PinLock.SWITCH_PROFILE) listOf(com.snacks.player.tv.ui.Screen.Home) else afterGap.filter { it !is com.snacks.player.tv.ui.Screen.Player }
        assertEquals("$lock: Kid's screens with the PIN", expected, screens())
        assertTrue("$lock: never the player again (${screens()})", screens().none { it is com.snacks.player.tv.ui.Screen.Player })
        log += "  the right PIN -> Kid on ${screens().map { it.javaClass.simpleName }} (before the lock: ${before.map { it.javaClass.simpleName }})"
        leave(graph)
        return log.joinToString("\n")
    }

    /**
     * The app opened again after Back left it: with its process still there (the same graph, the activity's content made
     * anew) and from a cold start (a new graph over the same stored sign-in). Then back to [graph] for the rest.
     */
    private fun reopen(graph: AppGraph, lock: PinLock): String {
        fun picker() = compose.onAllNodes(hasText("Who’s watching?")).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        fun nothingOfKids(at: String, app: AppGraph) {
            assertTrue("$lock, $at: no profile active", app.auth.state.value.active == null)
            assertTrue("$lock, $at: none of Kid's screens (${screens()}, ${kidTags()})", com.snacks.player.tv.ui.NavigatorProbe.current == null && kidTags().isEmpty())
            assertTrue("$lock, $at: the picker", picker())
        }
        shown.value = null
        settle(200)
        shown.value = graph
        loaded()
        nothingOfKids("reopened", graph)
        val cold = AppGraph(ApplicationProvider.getApplicationContext(), checkNotNull(lastStore))
        shown.value = cold
        loaded()
        nothingOfKids("a cold start", cold)
        assertTrue("$lock, a cold start: still signed in", cold.auth.state.value.signedIn)
        shown.value = null
        settle(200)
        runCatching { cold.music.stop() }
        cold.appScope.cancel()
        shown.value = graph
        loaded()
        nothingOfKids("back to the test's app", graph)
        return "the picker (kept process and cold start)"
    }

    /** Names of the view models [store] holds (none once cleared). */
    private fun keysOf(store: androidx.lifecycle.ViewModelStore): Set<String> = store.keys()

    /** A signed-in profile's own surfaces: the bar (Home's and every page's), Home's stage, its pictures and its rows. */
    private fun kidTags(): Set<String> = listOf("top-bar", "home-rows", "home-hero", "home-actions", "home-logo", "hero-picture")
        .filter { tag -> compose.onAllNodes(hasTestTag(tag), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty() }.toSet()

    /** Back held: MainActivity acts on Back's release only (its repeats go nowhere), so a hold is one Back after a while. */
    private fun heldBack() {
        settle(700)
        back()
    }

    /**
     * The Back paths the TV timed (Movies to Home, a person page to its title, an artist page to Music): the frames after
     * the Back, the focus keeper as it is, part 11's and none, in turn (each screen built again with the choice). The worst
     * frame and the first twelve frames together over the rounds. Run with SNACKS_BACK_COST (a number: the rounds each way).
     */
    @Test
    fun whatBackCostsFromMoviesAPersonPageAndAnArtistPage() {
        org.junit.Assume.assumeTrue("set SNACKS_BACK_COST to measure", System.getenv("SNACKS_BACK_COST") != null)
        val rounds = System.getenv("SNACKS_BACK_COST")?.toIntOrNull()?.coerceAtLeast(4) ?: 10
        val results = ArrayList<String>()
        fun frames(action: () -> Unit): Pair<Long, Long> {
            action()
            val times = (0 until 12).map {
                val start = System.nanoTime()
                settle(16)
                System.nanoTime() - start
            }
            return times.max() to times.sum()
        }
        // The keeper as it is, part 11's (one ledger node and requester per focusable), and none; in turn.
        val designs = listOf("now", "part 11", "none")
        fun measure(name: String, round: (design: String) -> Pair<Long, Long>) {
            val worst = designs.associateWith { ArrayList<Long>() }
            val all = designs.associateWith { ArrayList<Long>() }
            for (n in 0 until (rounds + 1) * designs.size) {
                // The order turns each round, so no design always comes first.
                val design = designs[(n + n / designs.size) % designs.size]
                com.snacks.player.tv.ui.FocusKeeper.on = design != "none"
                com.snacks.player.tv.ui.FocusKeeper.old = design == "part 11"
                val (w, a) = round(design)
                // The first round each way warms up.
                if (n >= designs.size) {
                    worst.getValue(design) += w
                    all.getValue(design) += a
                }
            }
            com.snacks.player.tv.ui.FocusKeeper.on = true
            com.snacks.player.tv.ui.FocusKeeper.old = false
            fun median(values: List<Long>) = values.sorted()[values.size / 2] / 1e6
            fun least(values: List<Long>) = values.minOrNull()!! / 1e6
            results += "%s (%d rounds each): worst frame median %s; least %s; twelve frames median %s".format(
                name, rounds,
                designs.joinToString(" / ") { "%s %.1f".format(it, median(worst.getValue(it))) },
                designs.joinToString(" / ") { "%s %.1f".format(it, least(worst.getValue(it))) },
                designs.joinToString(" / ") { "%s %.1f".format(it, median(all.getValue(it))) },
            )
        }
        val navigator = { com.snacks.player.tv.ui.NavigatorProbe.current!! }
        try {
            launch(Start.HOME)
            measure("Back from Movies to Home") {
                // Home built again with this round's choice (a page over it, and back), then its Movies tab.
                compose.runOnUiThread { navigator().push(com.snacks.player.tv.ui.Screen.Settings) }
                loaded()
                compose.runOnUiThread { navigator().pop() }
                loaded()
                toBar()
                repeat(4) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
                assertEquals("on Movies", "Movies", focusedText())
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                loaded()
                // (A grid card that had focus before takes it again as the grid shows: back up to the tab.)
                toBar()
                assertEquals("$it: on the Movies tab, its grid shown", "Movies", focusedText())
                frames { back() }.also { loaded() }
            }
            leave()
            launch(Start.FILM)
            measure("Back from a person page") {
                compose.runOnUiThread { navigator().push(com.snacks.player.tv.ui.Screen.Person(301)) }
                loaded()
                frames { compose.runOnUiThread { navigator().pop() } }.also { loaded() }
            }
            leave()
            launch(Start.HOME)
            toBar()
            repeat(4) { if (focusedText() != "Music") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            assertEquals("on Music", "Music", focusedText())
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            measure("Back from an artist page to Music") {
                compose.runOnUiThread { navigator().push(com.snacks.player.tv.ui.Screen.Detail(50)) }
                loaded()
                frames { compose.runOnUiThread { navigator().pop() } }.also { loaded() }
            }
        } finally {
            com.snacks.player.tv.ui.FocusKeeper.on = true
            com.snacks.player.tv.ui.FocusKeeper.old = false
        }
        println("Back cost:\n" + results.joinToString("\n"))
    }

    /**
     * What the text size and CutText add to the Back paths the TV timed (Movies to Home, a person page to its title): the
     * frames after the Back at Small and at Medium, with CutText and with the platform's Text (timing builds'
     * `plaintext`), in turn, each screen built again with the choice. The worst frame and the first twelve frames together
     * over the rounds. Run with SNACKS_TEXT_BACK_COST (a number: the rounds each way).
     */
    @Test
    fun whatTheTextSizeAndCutTextAddToBack() {
        org.junit.Assume.assumeTrue("set SNACKS_TEXT_BACK_COST to measure", System.getenv("SNACKS_TEXT_BACK_COST") != null)
        val rounds = System.getenv("SNACKS_TEXT_BACK_COST")?.toIntOrNull()?.coerceAtLeast(3) ?: 8
        val results = ArrayList<String>()
        val variants = listOf("small cut", "small plain", "medium cut", "medium plain")
        fun frames(action: () -> Unit): Pair<Long, Long> {
            action()
            val times = (0 until 12).map {
                val start = System.nanoTime()
                settle(16)
                System.nanoTime() - start
            }
            return times.max() to times.sum()
        }
        fun choose(graph: AppGraph, variant: String) {
            com.snacks.player.tv.PerfSwitches.apply(true, if (variant.endsWith("plain")) "plaintext" else "")
            compose.runOnUiThread { graph.updateSettings { it.copy(textSize = variant.substringBefore(' ')) } }
        }
        fun measure(name: String, round: (variant: String) -> Pair<Long, Long>) {
            val worst = variants.associateWith { ArrayList<Long>() }
            val all = variants.associateWith { ArrayList<Long>() }
            for (n in 0 until (rounds + 1) * variants.size) {
                // The order turns each round, so no choice always comes first; the first round each way warms up.
                val variant = variants[(n + n / variants.size) % variants.size]
                val (w, a) = round(variant)
                if (n >= variants.size) {
                    worst.getValue(variant) += w
                    all.getValue(variant) += a
                }
            }
            fun median(values: List<Long>) = values.sorted()[values.size / 2] / 1e6
            results += "%s (%d rounds each): worst frame median %s; twelve frames median %s".format(
                name, rounds,
                variants.joinToString(" / ") { "%s %.1f".format(it, median(worst.getValue(it))) },
                variants.joinToString(" / ") { "%s %.1f".format(it, median(all.getValue(it))) },
            )
        }
        val navigator = { com.snacks.player.tv.ui.NavigatorProbe.current!! }
        try {
            val (home, _) = launch(Start.HOME)
            measure("Back from Movies to Home") { variant ->
                choose(home, variant)
                // Home built again with this round's choice (a page over it, and back), then its Movies tab.
                compose.runOnUiThread { navigator().push(com.snacks.player.tv.ui.Screen.Settings) }
                loaded()
                compose.runOnUiThread { navigator().pop() }
                loaded()
                toBar()
                repeat(4) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
                assertEquals("on Movies", "Movies", focusedText())
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                loaded()
                toBar()
                assertEquals("$variant: on the Movies tab, its grid shown", "Movies", focusedText())
                frames { back() }.also { loaded() }
            }
            leave()
            val (film, _) = launch(Start.FILM)
            measure("Back from a person page") { variant ->
                choose(film, variant)
                compose.runOnUiThread { navigator().push(com.snacks.player.tv.ui.Screen.Person(301)) }
                loaded()
                frames { compose.runOnUiThread { navigator().pop() } }.also { loaded() }
            }
        } finally {
            com.snacks.player.tv.PerfSwitches.apply(true, "")
        }
        println("Text back cost:\n" + results.joinToString("\n"))
    }

    /**
     * What was taken out of the Back paths the TV timed (Movies to Home, a person page to its title), at Medium: the
     * frames after the Back as it is now, with the initials circle sized by a BoxWithConstraints again (`boxinitials`),
     * with a requester, an effect and a focus callback per grid card again (`gridrequesters`), and with both, in turn, each
     * screen built again with the choice. The worst frame and the first twelve frames together over the rounds. Run with
     * SNACKS_PIECES_COST (a number: the rounds each way).
     */
    @Test
    fun whatTheInitialsAndTheGridCardsCostOnBack() {
        org.junit.Assume.assumeTrue("set SNACKS_PIECES_COST to measure", System.getenv("SNACKS_PIECES_COST") != null)
        val rounds = System.getenv("SNACKS_PIECES_COST")?.toIntOrNull()?.coerceAtLeast(3) ?: 12
        val results = ArrayList<String>()
        val variants = listOf("now", "boxinitials", "gridrequesters", "boxinitials,gridrequesters")
        fun frames(action: () -> Unit): Pair<Long, Long> {
            action()
            val times = (0 until 12).map {
                val start = System.nanoTime()
                settle(16)
                System.nanoTime() - start
            }
            return times.max() to times.sum()
        }
        fun measure(name: String, round: (variant: String) -> Pair<Long, Long>) {
            val worst = variants.associateWith { ArrayList<Long>() }
            val all = variants.associateWith { ArrayList<Long>() }
            for (n in 0 until (rounds + 1) * variants.size) {
                // The order turns each round, so no choice always comes first; the first round each way warms up.
                val variant = variants[(n + n / variants.size) % variants.size]
                com.snacks.player.tv.PerfSwitches.apply(true, if (variant == "now") "" else variant)
                val (w, a) = round(variant)
                if (n >= variants.size) {
                    worst.getValue(variant) += w
                    all.getValue(variant) += a
                }
            }
            fun median(values: List<Long>) = values.sorted()[values.size / 2] / 1e6
            results += "%s (%d rounds each): worst frame median %s; twelve frames median %s".format(
                name, rounds,
                variants.joinToString(" / ") { "%s %.1f".format(it, median(worst.getValue(it))) },
                variants.joinToString(" / ") { "%s %.1f".format(it, median(all.getValue(it))) },
            )
        }
        val navigator = { com.snacks.player.tv.ui.NavigatorProbe.current!! }
        try {
            launch(Start.HOME)
            measure("Back from Movies to Home") { variant ->
                // Home built again with this round's choice (a page over it, and back), then its Movies tab.
                compose.runOnUiThread { navigator().push(com.snacks.player.tv.ui.Screen.Settings) }
                loaded()
                compose.runOnUiThread { navigator().pop() }
                loaded()
                toBar()
                repeat(4) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
                assertEquals("on Movies", "Movies", focusedText())
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                loaded()
                toBar()
                assertEquals("$variant: on the Movies tab, its grid shown", "Movies", focusedText())
                frames { back() }.also { loaded() }
            }
            leave()
            launch(Start.FILM)
            measure("Back from a person page") {
                compose.runOnUiThread { navigator().push(com.snacks.player.tv.ui.Screen.Person(301)) }
                loaded()
                frames { compose.runOnUiThread { navigator().pop() } }.also { loaded() }
            }
        } finally {
            com.snacks.player.tv.PerfSwitches.apply(true, "")
        }
        println("Pieces back cost:\n" + results.joinToString("\n"))
    }

    /**
     * The focus keeper's cost where it runs: Home, a grid (Movies) and a title page each built again from scratch, its
     * data in hand (Back to it from a page over it keeps its view models), the keeper on and off in turn. The time of the
     * first 48 ms of frames after the Back (the screen's composition, measure and layout happen in them). Run with
     * SNACKS_KEEPER_COST (a number: the rounds each way).
     */
    @Test
    fun whatTheFocusKeeperCostsOnHomeAGridAndATitlePage() {
        org.junit.Assume.assumeTrue("set SNACKS_KEEPER_COST to measure", System.getenv("SNACKS_KEEPER_COST") != null)
        val rounds = System.getenv("SNACKS_KEEPER_COST")?.toIntOrNull()?.coerceAtLeast(4) ?: 12
        val results = ArrayList<String>()
        fun measure(name: String) {
            val navigator = com.snacks.player.tv.ui.NavigatorProbe.current!!
            val times = mapOf(true to ArrayList<Long>(), false to ArrayList<Long>())
            var focusables = 0
            for (round in 0 until rounds * 2 + 2) {
                val on = round % 2 == 0
                com.snacks.player.tv.ui.FocusKeeper.on = on
                compose.runOnUiThread { navigator.push(com.snacks.player.tv.ui.Screen.Settings) }
                loaded()
                compose.runOnUiThread { navigator.pop() }
                val start = System.nanoTime()
                settle(48)
                val took = System.nanoTime() - start
                settle(600)
                loaded()
                // The first round each way warms up.
                if (round >= 2) times.getValue(on) += took
                focusables = compose.onAllNodes(androidx.compose.ui.test.SemanticsMatcher.keyIsDefined(SemanticsProperties.Focused), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).size
            }
            com.snacks.player.tv.ui.FocusKeeper.on = true
            fun median(values: List<Long>) = values.sorted()[values.size / 2] / 1e6
            fun spread(values: List<Long>) = values.sorted().let { "%.1f-%.1f".format(it[it.size / 4] / 1e6, it[it.size * 3 / 4] / 1e6) }
            results += "%s (%d focusables, %d rounds each way): median %.1f ms with the keeper (middle half %s), %.1f ms without (%s)".format(
                name, focusables, rounds, median(times.getValue(true)), spread(times.getValue(true)), median(times.getValue(false)), spread(times.getValue(false)),
            )
        }
        try {
            launch(Start.HOME)
            measure("Home")
            toBar()
            repeat(6) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            assertEquals("on the Movies tab", "Movies", focusedText())
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            loaded()
            key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            loaded()
            measure("the Movies grid")
            leave()
            launch(Start.FILM)
            measure("a title page")
        } finally {
            com.snacks.player.tv.ui.FocusKeeper.on = true
        }
        println("Focus keeper cost:\n" + results.joinToString("\n"))
    }

    @Test
    fun downFromHomesBarLandsOnTheStagesPlay() {
        launch(Start.HOME)
        toBar()
        assertTrue("in the bar (${focusedText()})", focusInBar())
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertTrue("on the stage's first button (${focusedText()})", focusedText().startsWith("Play") || focusedText().startsWith("Resume"))
    }

    @Test
    fun upFromATitlePageLandsOnItsTab() {
        launch(Start.FILM)
        assertTrue("on the title's first button (${focusedText()})", !focusInBar())
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        assertEquals("Up lands on the page's tab", "Movies", focusedText())
    }

    /** Up until focus is in the top bar (from Home's rows: the stage's buttons first). */
    private fun toBar() = repeat(3) { if (!focusInBar()) key(AndroidKeyEvent.KEYCODE_DPAD_UP) }

    /** A press of [code], then [wait] ms for the screen and the server. */
    private fun key(code: Int, wait: Long = 400) {
        tap(code)
        repeat(4) {
            network()
            settle(wait / 4)
        }
    }

    /** Time for pages to load (the server answers on its own threads) and screens to settle. */
    private fun loaded() = repeat(15) {
        network()
        settle(100)
    }

    /**
     * Until [fake] has answered everything asked of it (its count of answers still over four rounds of the main thread's
     * queue and frames, six seconds at most): a busy machine's server threads answer late, in real time.
     */
    private fun untilAnswered(fake: FakeSnacks, asked: () -> Boolean = { true }) {
        var still = 0
        var rounds = 0
        while ((still < 4 || !asked()) && rounds++ < 40) {
            val before = fake.answered.get()
            network()
            settle(150)
            still = if (fake.answered.get() == before) still + 1 else 0
        }
    }

    /** The focused button's own name (debug builds keep it in files/focus.txt). */
    private fun focusLabel(): String = runCatching { java.io.File(compose.activity.filesDir, "focus.txt").readText() }.getOrDefault("")

    private fun screens(): List<com.snacks.player.tv.ui.Screen> = com.snacks.player.tv.ui.NavigatorProbe.current?.stack?.map { it.screen }.orEmpty()

    private fun androidx.compose.ui.test.junit4.AndroidComposeTestRule<*, *>.onNodeWithTagIn(tag: String): androidx.compose.ui.geometry.Rect =
        onAllNodes(hasTestTag(tag)).fetchSemanticsNodes().first().boundsInRoot

    private fun walks(planned: List<Pair<Start, Long>>, steps: Int, backTwice: Boolean = false) {
        val plan = planned.map { (start, seed) -> start to seed + SEED_SHIFT * 1000 }
        for ((start, seed) in plan) walk(start, seed, steps, backTwice = backTwice)
        println("NavigationFuzzTest: ${plan.size} walks, $totalSteps steps, seeds ${plan.joinToString { "${it.second} (${it.first})" }}")
        println("NavigationFuzzTest reached: $reached")
    }

    private fun assertReached(vararg wanted: String) {
        val missing = wanted.filter { want -> reached.none { it.startsWith(want) } }
        assertTrue("the walks never reached $missing (reached $reached)", missing.isEmpty())
    }

    /**
     * The app signed in to a server of its own over [library], opened at [start] (a debug launch's page over Home), its
     * first page loaded. [prepare] runs once signed in, before anything shows.
     */
    private fun launch(start: Start, library: AwkwardLibrary = AwkwardLibrary(), household: Boolean = false, server: (FakeSnacks) -> Unit = {}, prepare: (AppGraph) -> Unit = {}): Pair<AppGraph, FakeSnacks> {
        val fake = FakeSnacks()
        servers += fake
        // Tokens dated now (the app's clock is the real one): a PIN profile's expired token would ask its PIN again at once.
        fake.clock = System.currentTimeMillis()
        if (household) {
            // Adult (no PIN) and Kid (PIN 1234), the picker first.
            fake.householdScoped = true
            fake.pins = mapOf(2 to "1234")
        } else {
            fake.householdScoped = false
            fake.users = fake.users.filter { it.contains("\"id\":1,") }
        }
        fake.home = { library.home() }
        fake.media = library::answer
        server(fake)
        ShadowLog.clear()
        backgroundFailures.clear()
        val graph = AppGraph(ApplicationProvider.getApplicationContext(), MemoryStore().also { lastStore = it })
        runBlocking {
            graph.auth.connect(fake.base)
            graph.auth.signIn("adult", "correct horse")
        }
        // (SNACKS_TEXT_SIZE: every walk and check at that text size, small, medium or large; else the default.)
        System.getenv("SNACKS_TEXT_SIZE")?.let { size -> graph.updateSettings { it.copy(textSize = size) } }
        prepare(graph)
        if (start != Start.HOME) {
            DebugSignIn.pendingTitle.value = DebugSignIn.TitleRequest(null, start.item, start.play, false, start.screen, null)
        }
        shown.value = graph
        // The first page loads (the server answers on its own threads).
        repeat(30) { network(); settle(50) }
        return graph to fake
    }

    /** One seeded walk of [steps] presses from [start], on a server of its own. */
    private fun walk(start: Start, seed: Long, steps: Int, jitterSeed: Long? = null, backTwice: Boolean = false) {
        val random = Random(seed)
        // Each walk holds its keys 16, 48 or 96 ms (by its seed), unless SNACKS_KEY_MS sets it.
        keyMs = System.getenv("SNACKS_KEY_MS")?.toLongOrNull() ?: longArrayOf(16L, 48L, 96L)[Math.floorMod(seed, 3L).toInt()]
        // (SNACKS_FUZZ_JITTER ms, with [jitterSeed]:) each gap a little longer, at random: the same presses at other timings.
        val jitter = jitterSeed?.let { Random(it) }
        val jitterMs = System.getenv("SNACKS_FUZZ_JITTER")?.toLongOrNull() ?: 0L
        val log = arrayListOf("start ${start.name}")
        var graph: AppGraph? = null
        var fake: FakeSnacks? = null
        try {
            val library = AwkwardLibrary()
            val players = com.snacks.player.tv.ui.player.PlayersAlive.count.get()
            val (app, server) = launch(start, library)
            graph = app
            fake = server
            check(server)
            var away = 0
            for (n in 0 until steps) {
                val press = pick(random, start)
                val gap = GAPS[random.nextInt(GAPS.size)]
                log += "$n ${press.name.lowercase()} then ${gap}ms"
                menuBacked = null
                val before = Prior(
                    inBar = focusInBar(), overlay = overlayShown(), label = focusLabel(),
                    picker = app.auth.state.value.active == null || com.snacks.player.tv.ui.NavigatorProbe.current?.top == null,
                )
                val depth = screens().size
                val panel = panelWithFocus()
                // (Keys still kept from before this press: it acts after them, from where they leave focus.)
                val keysKept = com.snacks.player.tv.ui.HeldKeys.busy
                press(press, random)
                // (Back twice walks:) a Back that brought a screen back (a page or the player closed): Back again at once.
                if (backTwice && press == Press.BACK && menuBacked == null && screens().size < depth && app.auth.state.value.active != null) {
                    val returned = screens()
                    back()
                    log[log.lastIndex] = log.last() + " (and Back again at once)"
                    settle(1500)
                    quiet(server)
                    checkBackAgain(app, returned)
                }
                if (random.nextInt(6) == 0) network()
                if (System.getenv("SNACKS_FUZZ_TRACE") == seed.toString() && n >= (System.getenv("SNACKS_FUZZ_TRACE_FROM")?.toIntOrNull() ?: 0)) {
                    println("TRACE $n ${press.name} gap $gap: " + where())
                    var left = gap
                    while (left > 0) { settle(minOf(50L, left)); left -= 50; println("TRACE   +${gap - left}: " + where()) }
                } else settle(gap + (jitter?.let { j -> if (jitterMs > 0) j.nextLong(jitterMs + 1) else 0L } ?: 0L))
                // A menu's Back reached its window (it is gone once a few frames have passed).
                menuBacked?.let { menu -> if (gap >= 300) reached += if (menu.isAttachedToWindow) "menu kept on Back" else "menu closed by Back" }
                if (n % DRAW_EVERY == 0) drawWindows()
                check(server)
                log[log.lastIndex] = log.last() + "  -> " + where()
                if (gap >= 1500) quiet(server)
                checkNavigation(app, press, gap, before, keysKept)
                checkPanelEdge(press, panel, keysKept)
                checkPlayback(library, players, press, gap)
                // Off Home's profile (Sign out, Switch profile, another server): a while on those screens, then back in.
                away = if (app.auth.state.value.active != null) 0 else away + 1
                if (away >= 40) {
                    away = 0
                    log += "  (back in)"
                    backIn(app, server)
                }
                totalSteps++
            }
            drawWindows()
            check(server)
        } catch (failure: Throwable) {
            println("NavigationFuzzTest failed: seed $seed from $start after ${log.size - 1} steps\n${log.joinToString("\n")}")
            throw AssertionError("seed $seed from $start failed at step ${log.size - 1} (${log.last()}); last steps:\n${log.takeLast(40).joinToString("\n")}", failure)
        } finally {
            fake?.let(::note)
            leave(graph)
        }
    }

    /**
     * Where focus was before a press: in the top bar, whether an overlay (a menu, the account menu, "Exit") showed, and
     * whether the profile picker did.
     */
    private class Prior(val inBar: Boolean, val overlay: Boolean, val label: String = "", val picker: Boolean = false)

    /** The direction of the last held D-pad key (a held Up may take focus into the top bar). */
    private var lastHeld = 0

    /**
     * The walk's checks of navigation itself, after every press: never the same screen twice in a row on the back stack;
     * once settled (a press followed by a second and a half), focus is somewhere, and in the top bar only when the press
     * took it there (Up, Back, a choice in an overlay opened from the bar, or the picker its account menu opened giving way:
     * the avatar); while a menu is open, focus is in it.
     */
    private fun checkNavigation(graph: AppGraph, press: Press, gap: Long, before: Prior, keysKept: Boolean = false) {
        // Only Home's confirmed exit leaves the app (the walks never confirm it).
        if (compose.activity.isFinishing) throw AssertionError("the app was left by ${press.name.lowercase()}")
        com.snacks.player.tv.ui.NavigatorProbe.current?.stack?.map { it.screen }?.zipWithNext()?.firstOrNull { it.first == it.second }?.let { twice ->
            throw AssertionError("the same screen twice in a row on the back stack: ${twice.first}")
        }
        if (gap >= 300) {
            val popupOpen = compose.onAllNodes(hasAnyAncestor(isPopup()) and hasClickAction(), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
            if (popupOpen && compose.onAllNodes(isFocused() and hasAnyAncestor(isPopup()), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isEmpty()) {
                throw AssertionError("a menu is open with focus outside it (on ${focusedText()})")
            }
            for (menu in listOf("filter-menu", "account-menu")) {
                val open = compose.onAllNodes(hasTestTag(menu), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
                if (open && compose.onAllNodes(isFocused() and hasAnyAncestor(hasTestTag(menu)), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isEmpty()) {
                    throw AssertionError("the $menu is open with focus outside it (on ${focusedText()})")
                }
            }
        }
        if (gap < 1500 || graph.auth.state.value.active == null) return
        // A screen with nothing to focus but its bar (an empty artist page, an empty Now Playing): left as bench18 has it.
        val focusables = compose.onAllNodes(
            androidx.compose.ui.test.SemanticsMatcher.keyIsDefined(SemanticsProperties.Focused) and !hasAnyAncestor(hasTestTag("top-bar")),
            useUnmergedTree = true,
        ).fetchSemanticsNodes(atLeastOneRootRequired = false)
        if (focusables.isEmpty()) return
        if (focusedNode() == null) throw AssertionError("focus is nowhere once settled")
        // Focus never sits on an element off the screen (scrolled away, cut off by its list or row) once settled.
        if (offScreenFocus()) throw AssertionError("focus on ${focusedText()} (${focusLabel()}) off the screen once settled, after ${press.name.lowercase()}")
        // (Where focus went is judged by this press alone, unless keys kept from before it acted first: their moves, not its.)
        if (keysKept) return
        val movedUp = press == Press.UP || press == Press.BACK || (press == Press.HOLD_DIRECTION && lastHeld == AndroidKeyEvent.KEYCODE_DPAD_UP)
        // Settings keeps its bar as it was (Right or Left from its rows may enter it; "Settings stays untouched").
        val sideways = press == Press.LEFT || press == Press.RIGHT ||
            (press == Press.HOLD_DIRECTION && (lastHeld == AndroidKeyEvent.KEYCODE_DPAD_LEFT || lastHeld == AndroidKeyEvent.KEYCODE_DPAD_RIGHT))
        val settingsSideways = sideways && com.snacks.player.tv.ui.NavigatorProbe.current?.top?.screen == com.snacks.player.tv.ui.Screen.Settings
        // (The picker giving way to the profile that was watching, its account menu left from: the avatar it hangs from.)
        val backToAvatar = before.picker && onAvatar()
        if (focusInBar() && !before.inBar && !movedUp && !before.overlay && !settingsSideways && !backToAvatar) {
            throw AssertionError("focus fell into the top bar (${focusedText()}) after ${press.name.lowercase()} (the picker before: ${before.picker}, on the avatar: ${onAvatar()})")
        }
        // Into the season tabs from outside them (Up from the first episode, Down from the buttons): the selected season's tab.
        val vertical = press == Press.UP || press == Press.DOWN
        val label = focusLabel()
        if (vertical && label == "season ${focusedText()}" && !before.label.startsWith("season ")) {
            selectedSeasonLabel()?.let { wanted ->
                if (label != "season $wanted") throw AssertionError("focus came into the season tabs on $label, not the selected season ($wanted)")
            }
        }
    }

    /**
     * Settled: the server has had nothing new to answer for a while (a page and its pictures loaded), up to three seconds
     * (a playback keeps reporting). The checks of where focus is wait for it.
     */
    private fun quiet(fake: FakeSnacks) {
        var still = 0
        var rounds = 0
        while (still < 3 && rounds++ < 20) {
            val before = fake.answered.get()
            network()
            settle(150)
            still = if (fake.answered.get() == before) still + 1 else 0
        }
    }

    private fun focusInBar(): Boolean =
        compose.onAllNodes(isFocused() and hasAnyAncestor(hasTestTag("top-bar")), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()

    /**
     * Back again at once after a Back brought [returned] back, settled: the app is still there; if the second Back was the
     * screen's own (no screen left), focus is at its top (the bar) or "Exit Snacks?" asks; either way focus is somewhere,
     * on the screen.
     */
    private fun checkBackAgain(graph: AppGraph, returned: List<com.snacks.player.tv.ui.Screen>) {
        if (compose.activity.isFinishing) throw AssertionError("the app was left by Back again at once")
        if (graph.auth.state.value.active == null) return
        if (screens() == returned && !focusInBar() && !overlayShown()) {
            throw AssertionError("Back again at once on ${returned.last()}: focus on ${focusedText()} (${focusLabel()}), not at its top")
        }
        val focusables = compose.onAllNodes(
            androidx.compose.ui.test.SemanticsMatcher.keyIsDefined(SemanticsProperties.Focused) and !hasAnyAncestor(hasTestTag("top-bar")),
            useUnmergedTree = true,
        ).fetchSemanticsNodes(atLeastOneRootRequired = false)
        if (focusables.isEmpty()) return
        if (focusedNode() == null) throw AssertionError("Back again at once on ${returned.last()}: focus is nowhere")
        if (offScreenFocus()) throw AssertionError("Back again at once on ${returned.last()}: focus on ${focusedText()} (${focusLabel()}) off the screen")
        reached += "back again at once"
    }

    /**
     * Panels focus moves within (by their tags), and the moves that must keep focus in them: their far edges, where focus
     * stays put. The Now Playing queue: every way but Left (back to the controls). An album's tracks: Down and Right. A
     * show's episodes: Right (Down from the last runs on into the sections below, as designed). A title page's last
     * section: Down and Right. Settings' rows: Down and Right (Left goes to the section's item, Up to the bar). The Up Next
     * card: Right (Up and Down bring the controls, as designed). A tab's grid and Search's results: Right (a line's last
     * card holds it; a short line's went up to the filter chips). (Menus: checked as open menus, focus never outside one.)
     */
    private val panelEdges = mapOf(
        "now-playing-queue" to setOf(AndroidKeyEvent.KEYCODE_DPAD_DOWN, AndroidKeyEvent.KEYCODE_DPAD_RIGHT, AndroidKeyEvent.KEYCODE_DPAD_UP),
        "album-tracks" to setOf(AndroidKeyEvent.KEYCODE_DPAD_DOWN, AndroidKeyEvent.KEYCODE_DPAD_RIGHT),
        "episode-rows" to setOf(AndroidKeyEvent.KEYCODE_DPAD_RIGHT),
        "title-last-section" to setOf(AndroidKeyEvent.KEYCODE_DPAD_DOWN, AndroidKeyEvent.KEYCODE_DPAD_RIGHT),
        "settings-rows" to setOf(AndroidKeyEvent.KEYCODE_DPAD_DOWN, AndroidKeyEvent.KEYCODE_DPAD_RIGHT),
        "up-next" to setOf(AndroidKeyEvent.KEYCODE_DPAD_RIGHT),
        "library-grid" to setOf(AndroidKeyEvent.KEYCODE_DPAD_RIGHT),
        "search-results" to setOf(AndroidKeyEvent.KEYCODE_DPAD_RIGHT),
    )

    /** Where a press began: the panel focus was in (by its tag; none while a change of screen is pending) and the screen on top. */
    private class PanelAt(val tag: String?, val screen: Any?, val node: Int? = null)

    private fun focusIn(tag: String) =
        compose.onAllNodes(isFocused() and hasAnyAncestor(hasTestTag(tag)) and !hasAnyAncestor(isPopup()), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()

    /** The panel focus is in now, by its tag (the single tests' look: their screen has settled). */
    private fun panelNow(): String? = panelEdges.keys.firstOrNull(::focusIn)

    /** The screen on top when last looked at, and since when (the leaving screen fades out over it meanwhile). */
    private var seenTop: Any? = null
    private var seenTopAt = 0L

    /**
     * The panel focus is in, on the screen on top: none while a change of screen is pending or the screen on top came
     * less than a fade ago (focus may still be on the screen fading out under it: a page's last row, an album's track).
     */
    private fun panelWithFocus(): PanelAt {
        val top = com.snacks.player.tv.ui.NavigatorProbe.current?.top
        val now = SystemClock.uptimeMillis()
        if (top !== seenTop) {
            seenTop = top
            seenTopAt = now
        }
        val settled = !com.snacks.player.tv.ui.ScreenChanges.pending && now - seenTopAt >= SCREEN_SETTLED_MS
        val tag = if (settled) panelEdges.keys.firstOrNull(::focusIn) else null
        return PanelAt(tag, top, tag?.let(::taggedNode))
    }

    /** The element tagged [tag] now (a page's last section is whichever section is last now). */
    private fun taggedNode(tag: String): Int? =
        compose.onAllNodes(hasTestTag(tag), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).firstOrNull()?.id

    /**
     * The video players and the playback sessions: never two live players at once; once no player screen is left and the
     * app has settled, none alive and every session the server made ended. [base]: players alive before the walk.
     */
    private fun checkPlayback(library: AwkwardLibrary, base: Int, press: Press, gap: Long) {
        val players = com.snacks.player.tv.ui.player.PlayersAlive.count.get() - base
        if (players > 1) throw AssertionError("$players live players after ${press.name.lowercase()}")
        if (gap < 1500 || com.snacks.player.tv.ui.ScreenChanges.pending || screens().any { it is com.snacks.player.tv.ui.Screen.Player }) return
        if (players != 0) throw AssertionError("a player left alive after the player closed ($players, after ${press.name.lowercase()})")
        val open = library.sessionsMade.keys - library.sessionsEnded
        if (open.isNotEmpty()) throw AssertionError("playback sessions never ended: $open (after ${press.name.lowercase()})")
    }

    /** A move from inside a panel that left it by one of its far edges (the queue's foot: focus fell to the controls). */
    private fun checkPanelEdge(press: Press, at: PanelAt, keysKept: Boolean = false) {
        val panel = at.tag ?: return
        val direction = when (press) {
            Press.LEFT -> AndroidKeyEvent.KEYCODE_DPAD_LEFT
            Press.RIGHT -> AndroidKeyEvent.KEYCODE_DPAD_RIGHT
            Press.UP -> AndroidKeyEvent.KEYCODE_DPAD_UP
            Press.DOWN -> AndroidKeyEvent.KEYCODE_DPAD_DOWN
            Press.HOLD_DIRECTION -> lastHeld
            else -> return
        }
        if (direction !in panelEdges.getValue(panel)) return
        // (A press behind kept keys, or still kept itself, acts after them: where focus is now is their doing, not its own.)
        if (keysKept || com.snacks.player.tv.ui.HeldKeys.busy) return
        // (Only on the same screen, settled: a move that changed the screen, or one still changing, is another matter.)
        if (com.snacks.player.tv.ui.NavigatorProbe.current?.top !== at.screen || com.snacks.player.tv.ui.ScreenChanges.pending) return
        // (The page's last section changed under focus: a season chosen brought its episodes after the seasons. Focus
        // stayed in the section it was in; it did not leave one at its far edge.)
        if (at.node != null && taggedNode(panel) != at.node) return
        val shown = compose.onAllNodes(hasTestTag(panel), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        val inMenu = compose.onAllNodes(isFocused() and hasAnyAncestor(isPopup()), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        if (shown && !inMenu && !focusIn(panel) && focusedNode() != null) {
            throw AssertionError("focus left $panel at its far edge (${press.name.lowercase()}): now on ${focusedText()} (${focusLabel()})")
        }
    }

    /** The focused element of the app's window (a menu's own window aside: a card, a chip, a button) has none of it on the screen. */
    private fun offScreenFocus(): Boolean {
        val focused = compose.onAllNodes(isFocused() and !hasAnyAncestor(isPopup()), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).lastOrNull()
            ?: return false
        val at = focused.boundsInRoot
        val screen = compose.onAllNodes(isRoot())[0].fetchSemanticsNode().boundsInRoot
        return at.width <= 0f || at.height <= 0f || at.bottom <= screen.top || at.top >= screen.bottom || at.right <= screen.left || at.left >= screen.right
    }

    /** A menu (its own window), the account menu or "Exit Snacks?" shows. */
    private fun overlayShown(): Boolean =
        compose.onAllNodes(hasAnyAncestor(isPopup()) and hasClickAction(), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty() ||
            compose.onAllNodes(hasTestTag("exit-dialog") or hasTestTag("account-menu"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty() ||
            compose.onAllNodes(hasTestTag("filter-menu"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()

    /** The screen on top and what has focus, for the walk's log. */
    private fun where(): String {
        val top = com.snacks.player.tv.ui.NavigatorProbe.current?.top?.screen?.let { it::class.simpleName + (if (it is com.snacks.player.tv.ui.Screen.Detail) "(${it.itemId})" else "") } ?: "start"
        val label = runCatching { java.io.File(compose.activity.filesDir, "focus.txt").readText() }.getOrDefault("")
        // A traced walk (SNACKS_FUZZ_TRACE) also shows Home's focus memory and Continue watching.
        val home = if (System.getenv("SNACKS_FUZZ_TRACE") == null) null else com.snacks.player.tv.ui.NavigatorProbe.current?.stack?.firstOrNull()?.viewModelStore?.let { store -> store.keys().mapNotNull { store[it] as? com.snacks.player.tv.ui.home.HomeViewModel }.firstOrNull() }
        val memory = home?.let { vm -> " {${vm.focus.key} ${vm.focus.pending} ${vm.state.value.tab} ${vm.state.value.rows.firstOrNull { it.kind == "continue" }?.items?.map { it.id }}}" }.orEmpty()
        return "$top: " + (if (focusedNode() == null) "no focus" else focusedText().take(40) + (if (label.isNotEmpty()) " [$label]" else "")) + (if (focusInBar()) " (bar)" else "") + memory
    }

    /** The focused element's text, for a failure's message. */
    private fun focusedText(): String =
        compose.onAllNodes(isFocused()).fetchSemanticsNodes(atLeastOneRootRequired = false).lastOrNull()?.let { node ->
            (node.config.getOrNull(SemanticsProperties.Text)?.joinToString { it.text } ?: node.config.getOrNull(SemanticsProperties.TestTag)) ?: "an element without text"
        } ?: "nothing"

    private fun pick(random: Random, start: Start): Press {
        val roll = random.nextInt(100)
        // In the player, Back leaves it at once: rarer there, so a walk spends its presses in it.
        val back = if (start.play && start != Start.NOW_PLAYING) 3 else 9
        return when {
            roll < 14 -> Press.LEFT
            roll < 28 -> Press.RIGHT
            roll < 42 -> Press.UP
            roll < 58 -> Press.DOWN
            roll < 72 -> Press.SELECT
            roll < 72 + back -> Press.BACK
            roll < 85 -> Press.HOLD_SELECT
            roll < 90 -> Press.DOUBLE_SELECT
            roll < 96 -> Press.HOLD_DIRECTION
            else -> Press.WAIT
        }
    }

    private fun press(press: Press, random: Random) {
        val selectOnExit = (press == Press.SELECT || press == Press.HOLD_SELECT || press == Press.DOUBLE_SELECT) && focusedTag() == "exit-confirm"
        when {
            selectOnExit -> back()
            press == Press.LEFT -> tap(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
            press == Press.RIGHT -> tap(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
            press == Press.UP -> tap(AndroidKeyEvent.KEYCODE_DPAD_UP)
            press == Press.DOWN -> tap(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            press == Press.SELECT -> tap(SELECT_KEYS[random.nextInt(SELECT_KEYS.size)])
            press == Press.BACK -> back()
            press == Press.HOLD_SELECT -> hold(SELECT_KEYS[random.nextInt(SELECT_KEYS.size)], 2 + random.nextInt(14))
            press == Press.DOUBLE_SELECT -> {
                val code = SELECT_KEYS[random.nextInt(SELECT_KEYS.size)]
                tap(code)
                settle(GAPS[random.nextInt(3)])
                tap(code)
            }
            press == Press.HOLD_DIRECTION -> {
                lastHeld = DIRECTIONS[random.nextInt(DIRECTIONS.size)]
                hold(lastHeld, 3 + random.nextInt(20))
            }
            else -> {
                // A wait. In the player, half the time the playback ends meanwhile, every way it can: at the title's end
                // (autoplay off, or the last episode), into Up Next (taken, or its countdown ran out), or at the end after
                // Up Next was dismissed; or at its end with a D-pad key held across it (its repeats then go nowhere).
                playerModel()?.takeIf { random.nextInt(2) == 0 }?.let { player ->
                    val way = random.nextInt(4)
                    val held = DIRECTIONS[random.nextInt(DIRECTIONS.size)]
                    val down = SystemClock.uptimeMillis()
                    if (way == 3) {
                        send(AndroidKeyEvent(down, down, AndroidKeyEvent.ACTION_DOWN, held, 0))
                        settle(50)
                    }
                    compose.runOnUiThread {
                        when (way) {
                            0, 3 -> player.skipCredits()
                            1 -> player.playNext()
                            else -> {
                                player.dismissEnd()
                                player.skipCredits()
                            }
                        }
                        // The session's end reported, as SessionReporter's onEnded does (the walks' playback never ends its own).
                        shown.value?.stateChanges?.touch()
                    }
                    if (way == 3) {
                        for (repeat in 1..(4 + random.nextInt(12))) {
                            settle(50)
                            val flags = if (repeat == 1) AndroidKeyEvent.FLAG_LONG_PRESS else 0
                            send(AndroidKeyEvent(down, down + repeat * 50L, AndroidKeyEvent.ACTION_DOWN, held, repeat, 0, 0, 0, flags))
                        }
                        send(AndroidKeyEvent(down, SystemClock.uptimeMillis(), AndroidKeyEvent.ACTION_UP, held, 0))
                    }
                    reached += listOf("player ended", "player into Up Next", "player ended after Up Next dismissed", "player ended under a held key")[way]
                }
                network()
                settle(1500)
            }
        }
    }

    /**
     * How long a key is held between its key-down and its key-up, as a remote sends them (frames pass between): one frame
     * unless SNACKS_KEY_MS says otherwise; the walks take 16, 48 or 96 ms by their seed.
     */
    private var keyMs = System.getenv("SNACKS_KEY_MS")?.toLongOrNull() ?: 16L

    /** A press and release of [code], to the focused element of the window in front. */
    private fun tap(code: Int) {
        val down = SystemClock.uptimeMillis()
        send(AndroidKeyEvent(down, down, AndroidKeyEvent.ACTION_DOWN, code, 0))
        settle(keyMs)
        send(AndroidKeyEvent(down, down + keyMs, AndroidKeyEvent.ACTION_UP, code, 0))
    }

    /** [code] held: its key-down repeated [repeats] times, 50 ms apart, as a remote sends it, then the release. */
    private fun hold(code: Int, repeats: Int) {
        val down = SystemClock.uptimeMillis()
        for (repeat in 0..repeats) {
            // What the activity lets through of a held Select (MainActivity: SelectRepeats); a menu's window takes every repeat.
            val filtered = code in SELECT_KEYS && windows().none { it.javaClass.name.endsWith("PopupLayout") }
            if (!filtered || SelectRepeats.passes(down = true, repeatCount = repeat)) {
                // As a remote sends a held key: the repeat count rising, FLAG_LONG_PRESS on the first repeat.
                val flags = if (repeat == 1) AndroidKeyEvent.FLAG_LONG_PRESS else 0
                send(AndroidKeyEvent(down, down + repeat * 50L, AndroidKeyEvent.ACTION_DOWN, code, repeat, 0, 0, 0, flags))
            }
            settle(50)
        }
        send(AndroidKeyEvent(down, down + (repeats + 1) * 50L, AndroidKeyEvent.ACTION_UP, code, 0))
    }

    /** Back as the remote sends it: its key-down, frames held ([keyMs]), its key-up, each to the window in front as it comes. */
    private fun back() {
        val down = SystemClock.uptimeMillis()
        backEvent(AndroidKeyEvent(down, down, AndroidKeyEvent.ACTION_DOWN, AndroidKeyEvent.KEYCODE_BACK, 0))
        settle(keyMs)
        backEvent(AndroidKeyEvent(down, down + keyMs, AndroidKeyEvent.ACTION_UP, AndroidKeyEvent.KEYCODE_BACK, 0))
    }

    /**
     * One of Back's key events, to the window in front as it comes (as the TV sends each key event to the window focused
     * then): a menu's window while one is up (it takes Back itself, and dismisses on the release), else the activity's
     * ([backAtPage]). Says which: [MENU] or [PAGE].
     */
    private fun backEvent(event: AndroidKeyEvent): String {
        val popup = windows().lastOrNull { it.javaClass.name.endsWith("PopupLayout") }
        if (popup == null) {
            backAtPage(event, waitShown = true)
            return PAGE
        }
        // (As the TV's window takes a key: before the IME first, then its own dispatch, unless taken there.)
        if (!popup.dispatchKeyEventPreIme(event)) popup.dispatchKeyEvent(event)
        menuBacked = popup
        return MENU
    }

    /**
     * One of Back's key events as MainActivity routes it: kept for a moment first (HeldKeys; never a kept one going out).
     * Its key-down goes no further but is counted (KeyActivity: a focus restore under way stops at it); its release, unless
     * the screen changed under the press, goes to the screens' Back once the screen changed to is composed (a few frames at
     * most, as MainActivity.backOnceShown waits; not when [waitShown] is false: a kept one going out, in a frame's step).
     */
    private fun backAtPage(event: AndroidKeyEvent, waitShown: Boolean) {
        if (com.snacks.player.tv.ui.HeldKeys.take(event)) return
        val down = event.action == AndroidKeyEvent.ACTION_DOWN
        if (!acrossScreens.passes(down, event.keyCode, event.repeatCount, com.snacks.player.tv.ui.ScreenChanges.count)) return
        if (down) {
            com.snacks.player.tv.ui.KeyActivity.count++
            return
        }
        if (event.isCanceled) return
        var waited = 0
        while (waitShown && com.snacks.player.tv.ui.ScreenChanges.pending && waited++ < 6) settle(16)
        compose.activity.onBackPressedDispatcher.onBackPressed()
    }

    /**
     * Back twice at once as the remote sends it: the first press held [hold1] ms, the second's key-down [gap] ms after the
     * first's, held [hold2] ms; each key event to the window in front as it comes ([backEvent]). Says where the second
     * went as a menu closed: its release at the menu's window, its key-down there and its release at the page, the whole
     * press at the page while focus was still coming back (a moment under way, Transits), or later. [delivery]: the
     * second's key events as the TV delivers them ([Delivery]).
     */
    private fun twoBacks(hold1: Long, gap: Long, hold2: Long, delivery: Delivery = Delivery.PLAIN): String {
        val first = SystemClock.uptimeMillis()
        var second = first
        var secondDown = ""
        var secondUp = ""
        var focusComing = false
        var canceled = false
        var dropped = false
        var lost = false
        // (Here the page's window is without focus from the menu's window going until the close's moment is over: at least
        // as long as on the TV, where it was 15-20 ms.)
        fun beforeFocus() = delivery == Delivery.CANCELED && windows().none { it.javaClass.name.endsWith("PopupLayout") } && com.snacks.player.tv.ui.Transits.busy
        var at = 0L
        // (In time order: the first's release before the second's key-down when they come together.)
        for ((offset, step) in listOf(0L to 0, hold1 to 1, gap to 2, gap + hold2 to 3).sortedBy { it.first }) {
            settleExactly(offset - at)
            at = offset
            when (step) {
                0 -> backEvent(AndroidKeyEvent(first, first, AndroidKeyEvent.ACTION_DOWN, AndroidKeyEvent.KEYCODE_BACK, 0))
                1 -> backEvent(AndroidKeyEvent(first, first + hold1, AndroidKeyEvent.ACTION_UP, AndroidKeyEvent.KEYCODE_BACK, 0))
                2 -> {
                    second = SystemClock.uptimeMillis()
                    focusComing = com.snacks.player.tv.ui.Transits.busy
                    // (The page's window without focus yet: the key-down goes nowhere.)
                    dropped = beforeFocus()
                    secondDown = if (dropped) PAGE else backEvent(AndroidKeyEvent(second, second, AndroidKeyEvent.ACTION_DOWN, AndroidKeyEvent.KEYCODE_BACK, 0))
                }
                else -> {
                    // (Lost with the menu's window: the release never comes.)
                    lost = delivery == Delivery.LOST && secondDown == MENU
                    if (!lost) {
                        val release = AndroidKeyEvent(second, second + hold2, AndroidKeyEvent.ACTION_UP, AndroidKeyEvent.KEYCODE_BACK, 0)
                        canceled = beforeFocus()
                        secondUp = backEvent(if (canceled) AndroidKeyEvent.changeFlags(release, release.flags or AndroidKeyEvent.FLAG_CANCELED) else release)
                    }
                }
            }
        }
        val way = when {
            lost -> DOWN_AT_MENU_RELEASE_LOST
            secondUp == MENU -> RELEASE_AT_MENU
            secondDown == MENU -> DOWN_AT_MENU_RELEASE_AT_PAGE
            focusComing -> AT_PAGE_AS_FOCUS_COMES_BACK
            else -> AT_PAGE_LATER
        }
        return way + (if (dropped) DROPPED else "") + (if (canceled) CANCELED else "")
    }

    /**
     * How the second of two quick Backs is delivered ([twoBacks]): plainly; as the TV delivers a key event reaching the
     * page after the menu's window has gone and before focus is back (the page's window without focus yet: Android drops
     * a key-down then, and passes a release on canceled); or with its release lost with the closing menu's window (the
     * key-down reached it, the release never comes).
     */
    private enum class Delivery { PLAIN, CANCELED, LOST }

    /**
     * Each of [QUICK_BACKS] in each [Delivery]: [open] (the menu open, from where the last left off), two Backs at once,
     * then where they ended ([ended]) against [slow] (where two slow Backs end). Fails on any that ends elsewhere, and
     * unless each way the second Back can land as the menu closes was reached. [name]: the menu, in the report.
     */
    private fun <T> twoBacksSwept(name: String, slow: T, open: () -> Unit, ended: () -> T) {
        fun menuUp() = windows().any { it.javaClass.name.endsWith("PopupLayout") }
        val missed = ArrayList<String>()
        val ways = LinkedHashMap<String, Int>()
        val report = ArrayList<String>()
        for (delivery in Delivery.values()) for ((hold1, gap, hold2) in QUICK_BACKS) {
            open()
            val way = twoBacks(hold1, gap, hold2, delivery)
            ways[way] = (ways[way] ?: 0) + 1
            loaded()
            val landed = ended()
            val asSlow = !menuUp() && landed == slow
            val press = "${if (delivery == Delivery.PLAIN) "" else delivery.name.lowercase() + " "}$hold1/$gap/$hold2 ms"
            if (!asSlow) missed += "$press ($way): ${if (menuUp()) "menu up, " else ""}$landed"
            report += "$press: $way; ${if (asSlow) "as two slow Backs" else "NOT: $landed"}"
        }
        println("$name, two Backs at once (held/gap/held):\n" + report.joinToString("\n"))
        assertTrue("$name: each as two slow Backs end ($slow): ${missed.size} not: $missed", missed.isEmpty())
        val reach = listOf(
            RELEASE_AT_MENU, DOWN_AT_MENU_RELEASE_AT_PAGE, AT_PAGE_AS_FOCUS_COMES_BACK, DOWN_AT_MENU_RELEASE_AT_PAGE + CANCELED,
            AT_PAGE_AS_FOCUS_COMES_BACK + DROPPED, DOWN_AT_MENU_RELEASE_LOST,
        )
        for (way in reach) assertTrue("$name: reached: $way ($ways)", way in ways)
    }

    /**
     * As [settle], with the app's clock (its frames, animations and timers) moving exactly [ms], as the main thread's does:
     * [settle] moves it on by whole frames (a step of 6 ms is a frame of 16 there), so between key events timed to the
     * millisecond the app would run ahead of the keys.
     */
    private fun settleExactly(ms: Long) {
        if (ms <= 0) {
            shadowOf(Looper.getMainLooper()).idle()
            return
        }
        var left = ms
        while (left > 0) {
            val step = minOf(SETTLE_STEP_MS, left)
            compose.mainClock.advanceTimeBy(step, ignoreFrameDuration = true)
            shadowOf(Looper.getMainLooper()).idleFor(Duration.ofMillis(step))
            refocusAsTheTvDoes()
            heldSteps.removeFirstOrNull()?.run()
            left -= step
        }
    }

    /** As MainActivity: a key that went down before the screen changed goes no further (its repeats and release). */
    private val acrossScreens = KeysAcrossScreens()

    private fun send(event: AndroidKeyEvent) {
        // (The screen as the key finds it: what was due drawn first.)
        val target = focusedNode() ?: compose.onAllNodes(isRoot())[0]
        // As MainActivity: held back for a moment (HeldKeys), kept before anything acts on it. (A menu's window has its
        // keys itself: they never pass through the activity.)
        val inMenu = compose.onAllNodes(isFocused() and hasAnyAncestor(isPopup()), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        if (!inMenu && com.snacks.player.tv.ui.HeldKeys.take(event)) return
        if (!acrossScreens.passes(event.action == AndroidKeyEvent.ACTION_DOWN, event.keyCode, event.repeatCount, com.snacks.player.tv.ui.ScreenChanges.count)) return
        // Counted as MainActivity counts keys (a restore of focus stops asking when one comes).
        if (event.action == AndroidKeyEvent.ACTION_DOWN) com.snacks.player.tv.ui.KeyActivity.count++
        // As MainActivity: a direction arms the cursor's tick (a menu's window arms it itself, as its keys come in).
        if (!inMenu) com.snacks.player.tv.ui.NavSound.key(compose.activity.window.decorView, event)
        try {
            target.performKeyPress(androidx.compose.ui.input.key.KeyEvent(event))
        } catch (lookup: AssertionError) {
            // The element went between finding it and pressing (a screen left): the press goes nowhere, as on the TV.
            if (lookup.message?.startsWith("Failed") != true) throw lookup
        }
    }

    /** The focused element of the window in front (a menu's, when one is open). */
    private fun focusedNode(): SemanticsNodeInteraction? {
        val focused = compose.onAllNodes(isFocused())
        val count = focused.fetchSemanticsNodes(atLeastOneRootRequired = false).size
        return if (count > 0) focused[count - 1] else null
    }

    private fun focusedTag(): String? =
        compose.onAllNodes(isFocused()).fetchSemanticsNodes(atLeastOneRootRequired = false).lastOrNull()?.config?.getOrNull(SemanticsProperties.TestTag)

    /** Time passes: [ms] of frames, and the main thread's queue (the server's answers, the app's timers) up to then. */
    private fun settle(ms: Long) {
        if (ms <= 0) {
            shadowOf(Looper.getMainLooper()).idle()
            return
        }
        // Frames and the main thread's queue take turns, as on the TV (a long stretch of frames alone never showed what
        // the server had answered meanwhile).
        var left = ms
        while (left > 0) {
            val step = minOf(SETTLE_STEP_MS, left)
            compose.mainClock.advanceTimeBy(step)
            shadowOf(Looper.getMainLooper()).idleFor(Duration.ofMillis(step))
            refocusAsTheTvDoes()
            heldSteps.removeFirstOrNull()?.run()
            left -= step
        }
    }

    /**
     * What the TV does when the element with focus leaves the screen (View.clearFocus -> rootViewRequestFocus): the window
     * asks for focus again at once and Compose takes it from the top down (the screen's entry rule, else top left). The
     * test window does not, so it is done here.
     */
    private fun refocusAsTheTvDoes() {
        val content = compose.activity.findViewById<android.view.ViewGroup>(android.R.id.content) ?: return
        val owner = generateSequence(listOf<View>(content)) { level -> level.flatMap { (it as? android.view.ViewGroup)?.let { group -> (0 until group.childCount).map(group::getChildAt) }.orEmpty() }.takeIf { it.isNotEmpty() } }
            .flatten().firstOrNull { it.javaClass.name.endsWith("AndroidComposeView") } ?: return
        if (!owner.hasFocus() && owner.isAttachedToWindow) owner.requestFocus(View.FOCUS_DOWN)
    }

    /** A moment for the server's answers to arrive (they come on OkHttp's threads). */
    private fun network() {
        Thread.sleep(12)
        shadowOf(Looper.getMainLooper()).idle()
    }

    /** Every window drawn (the activity's and any menu's), as the TV draws them each frame. */
    private fun drawWindows() {
        for (view in windows()) {
            if (view.width <= 0 || view.height <= 0) continue
            val key = view.width.toLong() shl 32 or view.height.toLong()
            val (_, canvas) = canvases.getOrPut(key) { Bitmap.createBitmap(view.width, view.height, Bitmap.Config.ARGB_8888).let { it to Canvas(it) } }
            view.draw(canvas)
        }
    }

    /** The windows on screen, in order (the activity's first, a menu's popup after it). */
    private fun windows(): List<View> {
        val global = Class.forName("android.view.WindowManagerGlobal").getMethod("getInstance").invoke(null)
        val field = global.javaClass.getDeclaredField("mViews").apply { isAccessible = true }
        @Suppress("UNCHECKED_CAST")
        return ArrayList(field.get(global) as List<View>).filter { it.isAttachedToWindow && it.visibility == View.VISIBLE }
    }

    /** Fails on a background thread's crash or a launch the app's policy caught (a bug either way). */
    private fun check(fake: FakeSnacks) {
        backgroundFailures.firstOrNull()?.let { (thread, error) -> throw AssertionError("thread $thread failed", error) }
        ShadowLog.getLogsForTag("SnacksFailure").firstOrNull()?.let { throw AssertionError("caught by LaunchFailures: ${it.msg}", it.throwable) }
        // The server's log of calls is kept short (it is only read for what was reached).
        if (fake.seen.size > 400) note(fake)
    }

    /** Notes what the server was asked for (and the screens the app logged) into [reached]. */
    private fun note(fake: FakeSnacks) {
        val calls = ArrayList(fake.seen)
        fake.seen.clear()
        for (call in calls) {
            val path = call.path.substringBefore('?').removePrefix("/api/media/v1/")
            val query = call.path.substringAfter('?', "")
            when {
                path == "items" -> {
                    reached += "grid " + Regex("type=([a-z]+)").find(query)?.groupValues?.get(1)
                    if (query.split('&').any { it.substringBefore('=') !in setOf("type", "sort", "skip", "take") }) reached += "filtered grid"
                }
                path.matches(Regex("items/2[1-3]")) || path.matches(Regex("items/3[2-3]")) -> reached += "season"
                path.startsWith("people/") -> reached += "person page"
                path == "search" -> reached += "search"
                path == "playback/sessions" && call.method == "POST" -> reached += "session"
                path.startsWith("me/continue/") -> reached += "hide"
                path.endsWith("/state") -> reached += "my list"
                path.endsWith("/watched") -> reached += "watched"
                path.startsWith("trickplay/") -> reached += "trickplay"
            }
        }
        // "pushed Detail", "root Home" (a pop's line names its caller too: its first two words are kept).
        ShadowLog.getLogsForTag("SnacksScreen").forEach { reached += it.msg.split(' ').take(2).joinToString(" ") }
        ShadowLog.clear()
    }

    private fun backIn(graph: AppGraph, fake: FakeSnacks) = runBlocking {
        val auth = graph.auth
        if (auth.state.value.addingAccount) auth.cancelAddAccount()
        runCatching { if (auth.state.value.serverUrl == null) auth.connect(fake.base) }
        runCatching { if (!auth.state.value.signedIn) auth.signIn("adult", "correct horse") }
        runCatching { if (auth.state.value.active == null) auth.activate(1, null) }
    }

    /** The walk's app goes (its screens, its event stream and music with its scope). */
    private fun leave(graph: AppGraph? = shown.value) {
        shown.value = null
        DebugSignIn.pendingTitle.value = null
        runCatching { settle(500) }
        graph?.let {
            runCatching { it.music.stop() }
            it.appScope.cancel()
        }
    }

    private companion object {
        /** Presses per walk (title, music and player walks take half as many, over more starts). */
        val STEPS = System.getenv("SNACKS_FUZZ_STEPS")?.toIntOrNull() ?: 400

        /** Other seeds for a longer hunt (each walk's seed moves by 1000 × this); 0 in the suite. */
        val SEED_SHIFT = System.getenv("SNACKS_FUZZ_SEED_SHIFT")?.toLongOrNull() ?: 0L
        const val DRAW_EVERY = 3
        /** A PIN profile's token in the idle locks: long enough to reach the page (or the player) first, then it ends. */
        const val IDLE_TOKEN_MS = 25_000L
        const val SETTLE_STEP_MS = 32L

        /** Where a key event went (backEvent): a menu's window, or the page's (the activity's). */
        const val MENU = "menu"
        const val PAGE = "page"

        /** Where the second of two quick Backs went as a menu closed (twoBacks). */
        const val RELEASE_AT_MENU = "its release at the menu's window as it eased out"
        const val DOWN_AT_MENU_RELEASE_AT_PAGE = "its key-down at the menu's window, its release at the page once that window had gone"
        const val AT_PAGE_AS_FOCUS_COMES_BACK = "the whole press at the page as focus came back"
        const val AT_PAGE_LATER = "the whole press at the page, focus back"
        const val DOWN_AT_MENU_RELEASE_LOST = "its key-down at the menu's window, its release lost with that window"
        const val CANCELED = ", the release canceled (the page's window without focus yet)"
        const val DROPPED = ", its key-down dropped (the page's window without focus yet)"

        /**
         * Two quick Backs (twoBacks: the first held, the second's key-down after the first's, the second held; ms): 40 to
         * 400 ms apart as quick presses (each held 40 ms) and as the TV's checks press (a tap, then a press held 81 ms),
         * and the TV's own timings.
         */
        val QUICK_BACKS = (40L..400L step 20L).map { gap -> Triple(40L, gap, 40L) } + (40L..400L step 20L).map { gap -> Triple(6L, gap, 81L) } +
            listOf(Triple(3L, 63L, 80L), Triple(5L, 65L, 82L), Triple(6L, 136L, 81L), Triple(6L, 137L, 81L))
        val GAPS = longArrayOf(0, 16, 50, 300, 1500)
        /** Select as the remote and keyboards send it: the keys tv-material's Surface took (and the press guard takes). */
        /** A screen on top this long is the only one drawn (the screen before it has faded out). */
        const val SCREEN_SETTLED_MS = 600L
        val SELECT_KEYS = intArrayOf(AndroidKeyEvent.KEYCODE_DPAD_CENTER, AndroidKeyEvent.KEYCODE_ENTER, AndroidKeyEvent.KEYCODE_NUMPAD_ENTER)
        val DIRECTIONS = intArrayOf(AndroidKeyEvent.KEYCODE_DPAD_LEFT, AndroidKeyEvent.KEYCODE_DPAD_RIGHT, AndroidKeyEvent.KEYCODE_DPAD_UP, AndroidKeyEvent.KEYCODE_DPAD_DOWN)
    }

    /**
     * The main thread's work after the Back on the paths the TV timed (Movies to Home; a person page to its title): its
     * CPU time and what it allocated in the Back and the twelve frames after it, over rounds, the first round warming up;
     * steadier than the frames' wall time. Run with SNACKS_BACK_WORK (a number: the rounds); timing switches from
     * SNACKS_SWITCHES, the text size from SNACKS_TEXT_SIZE. SNACKS_BACK_TRACE (a folder) records each Back's execution
     * samples there; SNACKS_BACK_COMPOSE counts the composable functions each Back composes (lines starting COMPOSED).
     */
    @Test
    fun theMainThreadsWorkOnBack() {
        org.junit.Assume.assumeTrue("set SNACKS_BACK_WORK to measure", System.getenv("SNACKS_BACK_WORK") != null)
        val rounds = System.getenv("SNACKS_BACK_WORK")?.toIntOrNull()?.coerceAtLeast(3) ?: 12
        // (The JVM's thread bean, by reflection: the unit tests compile against Android's library, which has none.)
        val bean = Class.forName("java.lang.management.ManagementFactory").getMethod("getThreadMXBean").invoke(null)
        val cpuTime = Class.forName("java.lang.management.ThreadMXBean").getMethod("getCurrentThreadCpuTime")
        val allocated = Class.forName("com.sun.management.ThreadMXBean").getMethod("getThreadAllocatedBytes", Long::class.javaPrimitiveType)
        val me = Thread.currentThread().id
        val results = ArrayList<String>()
        // (SNACKS_BACK_TRACE: a folder for a flight recording of each measured Back, its execution samples every ms; the
        // recorder from the JVM's own loader, as the test's sandbox may not load it.)
        val traceDir = System.getenv("SNACKS_BACK_TRACE")
        val recordingClass = traceDir?.let { Class.forName("jdk.jfr.Recording", true, ClassLoader.getSystemClassLoader()) }
        var traceName = "back"
        var traced = 0
        // (SNACKS_BACK_COMPOSE: every composable function composed in the measured Backs counted by name.)
        val composed = HashMap<String, Int>()
        var counting = false
        if (System.getenv("SNACKS_BACK_COMPOSE") != null) {
            @OptIn(androidx.compose.runtime.InternalComposeTracingApi::class)
            androidx.compose.runtime.Composer.setTracer(object : androidx.compose.runtime.CompositionTracer {
                override fun traceEventStart(key: Int, dirty1: Int, dirty2: Int, info: String) {
                    if (counting) composed.merge(info, 1, Int::plus)
                }
                override fun traceEventEnd() {}
                override fun isTraceInProgress() = true
            })
        }
        var countedBacks = 0
        // (The cuts worked out in a Back, where the build counts them (Cuts.workedOut); and the cut texts it shows.)
        val cutsClass = runCatching { Class.forName("com.snacks.player.tv.ui.Cuts") }.getOrNull()
        val cutsObject = cutsClass?.let { runCatching { it.getField("INSTANCE").get(null) }.getOrNull() }
        val cutsCounter = cutsClass?.methods?.firstOrNull { it.name.startsWith("getWorkedOut") }
        fun cutsSoFar(): Int? = cutsCounter?.invoke(cutsObject) as Int?
        var lastCuts: Int? = null
        val cutShown = androidx.compose.ui.test.SemanticsMatcher("a cut text") { node -> node.config.any { it.key.name == "CutFrom" } }
        fun work(action: () -> Unit): Pair<Long, Long> {
            counting = System.getenv("SNACKS_BACK_COMPOSE") != null
            if (counting) countedBacks++
            val cutsBefore = cutsSoFar()
            val recording = recordingClass?.getConstructor()?.newInstance()
            if (recording != null) {
                val settings = recordingClass.getMethod("enable", String::class.java).invoke(recording, "jdk.ExecutionSample")
                Class.forName("jdk.jfr.EventSettings", true, ClassLoader.getSystemClassLoader()).getMethod("withPeriod", java.time.Duration::class.java).invoke(settings, java.time.Duration.ofMillis(1))
                recordingClass.getMethod("start").invoke(recording)
            }
            val cpu = cpuTime.invoke(bean) as Long
            val bytes = allocated.invoke(bean, me) as Long
            action()
            repeat(12) { settle(16) }
            val spent = (cpuTime.invoke(bean) as Long - cpu) to (allocated.invoke(bean, me) as Long - bytes)
            counting = false
            lastCuts = cutsBefore?.let { cutsSoFar()!! - it }
            if (recording != null) {
                recordingClass.getMethod("stop").invoke(recording)
                recordingClass.getMethod("dump", java.nio.file.Path::class.java).invoke(recording, java.nio.file.Paths.get(traceDir, "$traceName-${traced++}.jfr"))
                recordingClass.getMethod("close").invoke(recording)
            }
            return spent
        }
        fun measure(name: String, round: () -> Pair<Long, Long>) {
            val cpu = ArrayList<Long>()
            val bytes = ArrayList<Long>()
            var cutsWorkedOut = 0
            var cutTexts = 0
            for (n in 0..rounds) {
                val (c, b) = round()
                if (n > 0) {
                    cpu += c
                    bytes += b
                    cutsWorkedOut += lastCuts ?: 0
                }
                if (n == rounds) cutTexts = compose.onAllNodes(cutShown, useUnmergedTree = true).fetchSemanticsNodes().size
            }
            fun median(values: List<Long>) = values.sorted()[values.size / 2]
            results += "%s (%d rounds): main thread CPU median %.1f ms (least %.1f); allocated median %d KB".format(
                name, rounds, median(cpu) / 1e6, cpu.minOrNull()!! / 1e6, median(bytes) / 1024,
            )
            results += "%s: cut texts shown after it %d; cuts worked out a Back %s".format(
                name, cutTexts, if (cutsCounter == null) "(not counted in this build)" else "%.2f".format(cutsWorkedOut.toDouble() / rounds),
            )
        }
        com.snacks.player.tv.PerfSwitches.apply(true, System.getenv("SNACKS_SWITCHES") ?: "")
        val navigator = { com.snacks.player.tv.ui.NavigatorProbe.current!! }
        try {
            launch(Start.HOME)
            traceName = "movies"
            measure("Back from Movies to Home") {
                // Home built again (a page over it, and back), then its Movies tab, and Back.
                compose.runOnUiThread { navigator().push(com.snacks.player.tv.ui.Screen.Settings) }
                loaded()
                compose.runOnUiThread { navigator().pop() }
                loaded()
                toBar()
                repeat(4) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
                assertEquals("on Movies", "Movies", focusedText())
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                loaded()
                toBar()
                assertEquals("on the Movies tab, its grid shown", "Movies", focusedText())
                work { back() }.also { loaded() }
            }
            leave()
            if (countedBacks > 0) {
                composed.entries.sortedByDescending { it.value }.forEach { results += "COMPOSED movies %.2f %s".format(it.value.toDouble() / countedBacks, it.key) }
                results += "Movies to Home, all composed a Back: %.1f".format(composed.values.sum().toDouble() / countedBacks)
                composed.clear()
                countedBacks = 0
            }
            launch(Start.FILM)
            traceName = "person"
            traced = 0
            measure("Back from a person page") {
                compose.runOnUiThread { navigator().push(com.snacks.player.tv.ui.Screen.Person(301)) }
                loaded()
                work { compose.runOnUiThread { navigator().pop() } }.also { loaded() }
            }
        } finally {
            com.snacks.player.tv.PerfSwitches.apply(true, "")
        }
        if (countedBacks > 0) {
            composed.entries.sortedByDescending { it.value }.forEach { results += "COMPOSED person %.2f %s".format(it.value.toDouble() / countedBacks, it.key) }
            results += "Person, all composed a Back: %.1f".format(composed.values.sum().toDouble() / countedBacks)
        }
        println("Back work:\n" + results.joinToString("\n"))
    }
}
