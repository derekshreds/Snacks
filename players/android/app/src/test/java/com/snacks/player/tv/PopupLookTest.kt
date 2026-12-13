package com.snacks.player.tv

import android.graphics.Bitmap
import android.graphics.Canvas
import android.os.Looper
import android.os.SystemClock
import android.view.View
import androidx.activity.ComponentActivity
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.unit.dp
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.ui.semantics.SemanticsNode
import androidx.compose.ui.semantics.SemanticsProperties
import androidx.compose.ui.semantics.getOrNull
import androidx.compose.ui.test.SemanticsNodeInteraction
import androidx.compose.ui.test.hasAnyAncestor
import androidx.compose.ui.test.hasClickAction
import androidx.compose.ui.test.hasTestTag
import androidx.compose.ui.test.isFocused
import androidx.compose.ui.test.isRoot
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.performKeyPress
import androidx.test.core.app.ApplicationProvider
import com.snacks.player.tv.auth.DebugSignIn
import com.snacks.player.tv.playback.PlaybackFlags
import com.snacks.player.tv.ui.SnacksTvApp
import kotlinx.coroutines.cancel
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode
import java.io.File
import java.time.Duration
import android.view.KeyEvent as AndroidKeyEvent

/**
 * The app's menus, dialogs and overlays, each opened the way the remote opens it over the page it belongs to, checked for
 * the menus' one shape: every row as wide as the panel's inside, one left edge, the panel its rows plus its padding, and
 * on screen. With SNACKS_POPUP_SHOTS (a directory) each is also drawn at 1920×1080, every window in its place, focused on
 * its first item and on another.
 */
@RunWith(RobolectricTestRunner::class)
@Config(qualifiers = "w960dp-h540dp-xhdpi")
@GraphicsMode(GraphicsMode.Mode.NATIVE)
class PopupLookTest {

    @get:Rule
    @OptIn(androidx.compose.ui.test.ExperimentalTestApi::class)
    val compose = createAndroidComposeRule<ComponentActivity>(kotlinx.coroutines.test.StandardTestDispatcher())

    private val shown = mutableStateOf<AppGraph?>(null)
    /** A popup drawn on its own (one the test app cannot reach), instead of the app. */
    private val alone = mutableStateOf<(@Composable () -> Unit)?>(null)
    private var fake: FakeSnacks? = null
    private var wasMuted = false
    private val shots = System.getenv("SNACKS_POPUP_SHOTS")?.let { File(it).apply { mkdirs() } }
    private val checks = System.getenv("SNACKS_POPUP_NOCHECK") == null

    @Before
    fun setUp() {
        LeaveApp.noteLaunch(testBuild = true, testExtraPresent = true)
        wasMuted = PlaybackFlags.muted
        PlaybackFlags.apply(testBuild = true, extraPresent = true, extraValue = true)
        // The stage's clock stands at one time (its "ends at" line the same in every drawing, whatever the minute).
        wasStageClock = com.snacks.player.tv.ui.home.HeroClock.now
        com.snacks.player.tv.ui.home.HeroClock.now = { STAGE_CLOCK_MS }
        compose.mainClock.autoAdvance = false
        compose.setContent {
            alone.value?.let { content -> content() } ?: shown.value?.let { graph -> key(graph) { SnacksTvApp(graph) } }
        }
    }

    private var wasStageClock: () -> Long = System::currentTimeMillis

    @After
    fun tearDown() {
        leave()
        com.snacks.player.tv.ui.home.HeroClock.now = wasStageClock
        PlaybackFlags.apply(testBuild = true, extraPresent = true, extraValue = wasMuted)
    }

    @Test
    fun theAccountMenu() {
        launch()
        toBar()
        // The avatar ends the bar.
        repeat(12) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 150) }
        val avatar = focusedBounds()
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        assertTrue("the account menu shows", exists("account-menu"))
        assertEquals("focus starts on Switch profile", "Switch profile", focusLabel())
        menuShape("account-menu")
        hangsFrom("account-menu", avatar, endAligned = true)
        shot("account-menu-1")
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertEquals("Down twice: Sign out", "Sign out", focusLabel())
        shot("account-menu-2")
        back()
        leave()
        // The same menu over a page (its own bar).
        launch(item = 1)
        toBar()
        repeat(12) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 150) }
        val pageAvatar = focusedBounds()
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        assertTrue("the account menu shows over a page", exists("account-menu"))
        menuShape("account-menu")
        hangsFrom("account-menu", pageAvatar, endAligned = true)
        shot("account-menu-page")
        back()
        // The page scrolled until its bar has slid away, a card's page opened from there and Back (the page built again,
        // scrolled, its bar away), then up into the bar: the menu still hangs from the avatar where the bar has come back.
        repeat(8) { if (!barAway()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("the bar has slid away", barAway())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        quiet()
        back()
        quiet()
        assertTrue("back on the page, scrolled, its bar away (${focusLabel()})", barAway())
        avatarMenuFromBelow("account-menu-page-scrolled")
        back()
        leave()
        // Home, its rail scrolled, a card's page and Back, then up into the bar.
        launch()
        repeat(4) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        quiet()
        back()
        quiet()
        avatarMenuFromBelow("account-menu-home-scrolled")
    }

    /** Up into the bar from wherever focus is, along to the avatar, its menu opened: it hangs from the avatar. */
    private fun avatarMenuFromBelow(name: String) {
        repeat(14) { if (!focusInBar()) key(AndroidKeyEvent.KEYCODE_DPAD_UP) }
        assertTrue("up in the bar (${focusLabel()})", focusInBar())
        repeat(12) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 150) }
        settle(600)
        val avatar = focusedBounds()
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        assertTrue("the account menu shows", exists("account-menu"))
        menuShape("account-menu")
        hangsFrom("account-menu", avatar, endAligned = true)
        shot(name)
    }

    /** The page's bar has slid up out of sight (its layer moved it above the screen). */
    private fun barAway(): Boolean =
        compose.onAllNodes(hasTestTag("top-bar"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false)
            .lastOrNull()?.boundsInRoot?.let { it.bottom <= 1f } ?: false

    /**
     * The account menu on every page with chips under it (Movies, TV Shows, Music): no chip shows cut off at its edges
     * (the chips fade out while it is open), and they are back once it closes.
     */
    @Test
    fun theAccountMenuOverAPagesChips() {
        launch()
        for ((tab, name) in listOf("Movies" to "movies", "TV Shows" to "tvshows", "Music" to "music")) {
            toBar()
            repeat(8) { if (focusedText() != tab) key(AndroidKeyEvent.KEYCODE_DPAD_LEFT, 120) }
            repeat(6) { if (focusedText() != tab) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 150) }
            assertEquals("on the $tab tab", tab, focusedText())
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            quiet()
            toBar()
            if (checks) assertTrue("$tab: its chips show", drawnBesidePanel("page-chips", "account-menu"))
            repeat(12) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 120) }
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            assertTrue("$tab: the account menu shows", exists("account-menu"))
            menuShape("account-menu")
            if (checks) assertTrue("$tab: no chip drawn past the account menu", !drawnBesidePanel("page-chips", "account-menu"))
            shot("account-menu-$name")
            back()
            settle(500)
            if (checks) assertTrue("$tab: the chips back once the menu closed", drawnBesidePanel("page-chips", "account-menu"))
        }
    }

    @Test
    fun theQuickMenu() {
        launch()
        // Down from the stage into Continue watching, then Select held.
        repeat(4) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on a Continue watching card (${focusLabel()})", focusLabel().startsWith("card "))
        // On the first, a middle and the last card (three in the row): the stage's words show; the menu opened, none of
        // them is drawn (anywhere behind or around it); closed, they come back, the card's own.
        for ((index, place) in listOf("first", "middle", "last").withIndex()) {
            if (index > 0) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
            settle(600)
            val card = focusLabel()
            assertTrue("on the $place card (${card})", card.startsWith("card Continue Watching #$index"))
            val cardBounds = focusedBounds()
            val words = heroWords()
            if (checks) assertTrue("the stage's words show on the $place card", stageWordsDrawn())
            hold(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 12)
            settle(600)
            assertEquals("focus starts on Play ($place)", "menu Play", focusLabel())
            menuShape("menu-panel")
            if (checks) assertTrue("no stage words drawn behind the quick menu on the $place card", !stageWordsDrawn())
            shot("quick-menu-$place")
            if (index == 0) {
                shot("quick-menu-1")
                key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
                key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
                shot("quick-menu-2")
            }
            back()
            settle(600)
            // (Focus never left the card in the page's own window, so its focus label is not written again: its place is checked.)
            assertEquals("Back: focus on the $place card again", cardBounds, focusedBounds())
            if (checks) {
                assertTrue("the stage's words back after the menu on the $place card", stageWordsDrawn())
                assertEquals("the stage shows the $place card's title again", words, heroWords())
            }
        }
    }

    /** The texts of Home's stage (its title, facts and overview). */
    private fun heroWords(): List<String> =
        compose.onAllNodes(hasAnyAncestor(hasTestTag("home-hero")) and androidx.compose.ui.test.SemanticsMatcher.keyIsDefined(SemanticsProperties.Text), useUnmergedTree = true)
            .fetchSemanticsNodes(atLeastOneRootRequired = false).map { node -> node.config[SemanticsProperties.Text].joinToString { it.text } }

    /**
     * Whether any of the stage's words is drawn: the page's window drawn (the menu's own window apart), and, where the
     * stage's texts lie, any sharp edge (a letter's) between neighbouring pixels; with the words faded out only the
     * smooth backdrop is left there.
     */
    private fun stageWordsDrawn(): Boolean {
        val nodes = compose.onAllNodes(hasAnyAncestor(hasTestTag("home-hero")) and androidx.compose.ui.test.SemanticsMatcher.keyIsDefined(SemanticsProperties.Text), useUnmergedTree = true)
            .fetchSemanticsNodes(atLeastOneRootRequired = false)
        assertTrue("the stage has its texts", nodes.isNotEmpty())
        val decor = compose.activity.window.decorView
        val image = Bitmap.createBitmap(decor.width, decor.height, Bitmap.Config.ARGB_8888)
        decor.draw(Canvas(image))
        var sharpest = 0
        for (node in nodes) {
            val b = node.boundsInRoot
            val x0 = b.left.toInt().coerceIn(0, image.width - 2)
            val x1 = b.right.toInt().coerceIn(x0 + 1, image.width - 1)
            val y0 = b.top.toInt().coerceIn(0, image.height - 1)
            val y1 = b.bottom.toInt().coerceIn(y0 + 1, image.height)
            for (y in y0 until y1) {
                var last = luma(image.getPixel(x0, y))
                for (x in x0 + 1..x1) {
                    val now = luma(image.getPixel(x, y))
                    sharpest = maxOf(sharpest, kotlin.math.abs(now - last))
                    last = now
                }
            }
        }
        return sharpest > SHARP_EDGE
    }

    private fun luma(pixel: Int): Int = (299 * ((pixel shr 16) and 0xFF) + 587 * ((pixel shr 8) and 0xFF) + 114 * (pixel and 0xFF)) / 1000

    @Test
    fun exitOverHome() {
        launch()
        toBar()
        back()
        settle(500)
        assertTrue("Exit asks", exists("exit-dialog"))
        shot("exit-home-1")
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        shot("exit-home-2")
    }

    /**
     * "Exit Snacks?" over Home reached by two Backs from Search's top (Search to Home, then Home's own Back) and from
     * Movies' top (to the Home tab, then Home's own Back), slowly and at once: Home under the dialog is the same picture
     * either way (but for the stage's clock).
     */
    @Test
    fun exitOverHomeIsTheSameAfterTwoBacksFastOrSlow() {
        fun twoBacks(from: String, fast: Boolean): Pair<Bitmap, List<androidx.compose.ui.geometry.Rect>> {
            if (from == "search") {
                launch(screen = "search")
                toBar()
            } else {
                launch()
                toBar()
                repeat(4) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
                repeat(4) { network(); settle(200) }
            }
            assertTrue("in $from's bar", focusInBar())
            if (fast) {
                back(settled = false)
                back(settled = false)
            } else {
                back()
                back()
            }
            repeat(4) { network(); settle(400) }
            quiet()
            assertTrue("Exit asks (${if (fast) "at once" else "slowly"})", exists("exit-dialog"))
            shot("exit-home-from-$from-" + if (fast) "two-backs-at-once" else "two-backs-slowly")
            val image = decorDrawn()
            // The stage's clock ("Ends 2:14 AM") moves with the minute: left out of the comparison.
            val clock = compose.onAllNodes(androidx.compose.ui.test.hasText("Ends", substring = true), useUnmergedTree = true)
                .fetchSemanticsNodes(atLeastOneRootRequired = false).map { it.boundsInRoot }
            leave()
            return image to clock
        }
        for (from in listOf("search", "movies")) {
            val (slow, clockSlow) = twoBacks(from, fast = false)
            val (fast, clockFast) = twoBacks(from, fast = true)
            val left = (clockSlow + clockFast).map { it.inflate(4f) }
            var differing = 0
            var box: String? = null
            for (y in 0 until slow.height) for (x in 0 until slow.width) {
                if (left.any { it.contains(androidx.compose.ui.geometry.Offset(x.toFloat(), y.toFloat())) }) continue
                if (slow.getPixel(x, y) != fast.getPixel(x, y)) {
                    differing++
                    if (box == null) box = "first at $x,$y"
                }
            }
            println("PopupLook: Exit over Home from $from's top, two Backs slowly or at once: $differing pixels differ ($box)")
            if (checks) assertEquals("from $from's top: Home under \"Exit Snacks?\" the same after two Backs at once as after two slow ones ($box)", 0, differing)
        }
    }

    @Test
    fun exitOverThePickerAndThePinPad() {
        launch(household = true)
        back()
        settle(500)
        assertTrue("Exit asks over the picker", exists("exit-dialog"))
        shot("exit-picker-1")
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        shot("exit-picker-2")
        back()
        settle(500)
        // Add profile (the dashed circle at the end) focused: how its lift looks. Its inside shows the page as it does at
        // rest (no shadow through it); its lift's shadow falls below it.
        val rest = decorDrawn()
        repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        shot("picker-add-profile")
        if (checks) {
            assertEquals("on Add profile", "Add profile", focusLabel())
            val (inside, below) = addProfileShadow(rest, decorDrawn())
            println("PopupLook: Add profile, inside $inside, below $below")
            assertTrue("Add profile's inside as at rest, no shadow through it (largest difference $inside)", inside <= 1)
            assertTrue("Add profile's shadow just outside it (darker by up to $below)", below >= 3)
        }
        repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
        // Kid (beside Adult) has a PIN: its pad.
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(500)
        assertTrue("the PIN pad", compose.onAllNodes(androidx.compose.ui.test.hasText("Enter your PIN"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
        shot("pin-pad-1")
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        shot("pin-pad-2")
    }

    /**
     * A PIN whose length the server sends unlocks as its last digit goes in: the pad has no → key, and four digits send the
     * PIN without another press (a PIN of unknown length keeps the → key: exitOverThePickerAndThePinPad's pin-pad-1).
     * (SNACKS_POPUP_SHOTS: pin-pad-known-length.)
     */
    @Test
    fun aPinOfKnownLengthUnlocksAtItsLastDigit() {
        launch(household = true)
        val fake = fake!!
        fake.users = listOf(FakeSnacks.user(1, "adult", "Household Adult", pin = false), FakeSnacks.user(2, "kid", "Household Kid", pin = true, pinLength = 4))
        runBlocking { shown.value!!.auth.refreshProfiles() }
        repeat(10) { network(); settle(48) }
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(500)
        assertTrue("the PIN pad", compose.onAllNodes(androidx.compose.ui.test.hasText("Enter your PIN"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
        shot("pin-pad-known-length")
        val sent = fake.seen.count { it.path.startsWith("/api/media/v1/auth/token") }
        // With the remote: Select on 1, Right + Select on 2 and 3 (focus starts on 1).
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT); key(AndroidKeyEvent.KEYCODE_DPAD_CENTER) }
        repeat(5) { network(); settle(48) }
        assertEquals("three digits send nothing", sent, fake.seen.count { it.path.startsWith("/api/media/v1/auth/token") })
        // The last row is [ (empty) 0 ⌫ ]: Down from 8 lands on 0, Left from 0 stays there (never up to 7), Right is ⌫.
        key(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
        repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("on 8", "8", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertEquals("Down from 8: 0", "0", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
        assertEquals("Left from 0: nothing there, 0 stays", "0", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        assertTrue("Right from 0: ⌫ (${focusedText()})", focusedText() !in listOf("0", "9", "nothing"))
        key(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
        // To 4: Up (8), Up (5), Left (4), Select.
        repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_UP) }
        key(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
        assertEquals("on 4", "4", focusedText())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        repeat(20) { network(); settle(48) }
        val tokens = fake.seen.filter { it.path.startsWith("/api/media/v1/auth/token") }.drop(sent)
        assertEquals("the fourth digit sends the PIN once (${tokens.map { it.body }})", 1, tokens.size)
        assertTrue("with the PIN typed", tokens.single().body.contains("\"pin\":\"1234\""))
        assertEquals("Kid is in", 2, shown.value!!.auth.state.value.active?.id)
    }

    /**
     * Previews on Home are opt-in: off (the default), however long one rests on a title with a clip, no clip is asked for;
     * on (Settings › Interface), resting on such a title asks for its clip after the dwell, and a key lets it go (the
     * player released: the stage is the picture again).
     */
    @Test
    fun previewsOnHomeAreOptIn() {
        launch(setup = { previews = true })
        val server = fake!!
        val clips = { server.seen.count { it.path.startsWith("/api/media/v1/previews/") } }
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 600)
        repeat(40) { network(); settle(200) }
        assertEquals("off by default: no clip asked for", 0, clips())
        assertEquals(false, shown.value!!.settings.value.homePreviews)

        compose.runOnUiThread { shown.value!!.updateSettings { it.copy(homePreviews = true) } }
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 600)
        repeat(40) { network(); settle(200) }
        assertTrue("on: resting on a title with a clip asks for it (${server.seen.takeLast(5).map { it.path }})", clips() >= 1)
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 600)
        repeat(10) { network(); settle(100) }
        assertEquals("the stage is the picture again", 0, compose.onAllNodes(androidx.compose.ui.test.hasTestTag("stage-preview"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).size)
        compose.runOnUiThread { shown.value!!.updateSettings { it.copy(homePreviews = false) } }
    }

    @Test
    fun theFilterAndSortMenus() {
        launch()
        toBar()
        repeat(6) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        quiet()
        for ((chip, name) in listOf("Genre" to "filter-genre", "A to Z" to "sort-menu")) {
            assertTrue("the $chip chip", focusOnText(chip))
            val bounds = focusedBounds()
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            settle(400)
            assertTrue("the $chip menu shows", exists("filter-menu"))
            menuShape("filter-menu")
            hangsFrom("filter-menu", bounds, endAligned = false)
            shot("$name-1")
            key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            shot("$name-2")
            back()
            settle(500)
        }
        // Music's sort, at the other end of its header.
        toBar()
        repeat(6) { if (focusedText() != "Music") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        quiet()
        assertTrue("Music's sort chip", focusOnText("A to Z"))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(400)
        menuShape("filter-menu")
        shot("music-sort-1")
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        shot("music-sort-2")
    }

    /** The stage on an episode: Play, Details and its show's My List, My List current (SNACKS_POPUP_SHOTS: stage-episode-mylist). */
    @Test
    fun theStageOnAnEpisodeShowsItsShowsMyList() {
        launch()
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        repeat(3) { if (!focusLabel().endsWith("My List")) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on the show's My List", "✓  My List", focusLabel())
        settle(600)
        shot("stage-episode-mylist")
    }

    /**
     * A show's page opened by Go to details on an episode far down its season (S1 · E9 of twelve): its season shown, the
     * page scrolled to the episode's row, focus on it (show-landed-episode).
     */
    @Test
    fun theShowPageLandedOnAMidSeasonEpisode() {
        launch(setup = { longSeasonOne = true; continueIds = listOf(66, 1, 3) })
        hold(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 12)
        settle(600)
        repeat(3) { if (focusLabel() != "menu Go to details") key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        repeat(15) { network(); settle(100) }
        quiet()
        assertEquals("on the episode's row", "episode S1 · E9", focusLabel())
        shot("show-landed-episode")
    }

    /**
     * A long run's season select (more seasons than tabs fit): the page at rest, focus on the select, its menu (the
     * selected season checked, each season's episode count), the menu down to Season 25, and Season 25 chosen
     * (season-select-rest, -focused, -menu, -menu-season-25, -chosen).
     */
    @Test
    fun aLongRunsSeasonSelect() {
        launch(item = 600)
        repeat(15) { network(); settle(100) }
        quiet()
        shot("season-select-rest")
        repeat(5) { if (!focusLabel().startsWith("season ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("on the season select", "season select Season 1", focusLabel())
        shot("season-select-focused")
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(600)
        assertEquals("its menu, on Season 1", "menu Season 1", focusLabel())
        shot("season-select-menu")
        repeat(30) { if (focusLabel() != "menu Season 25") key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("down to Season 25", "menu Season 25", focusLabel())
        shot("season-select-menu-season-25")
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        repeat(15) { network(); settle(100) }
        quiet()
        shot("season-select-chosen")
    }

    /**
     * A season of 150 episodes, its numbers on one line: the page landed on E99, on E100, and on E150 with E146 to E149
     * above it (episode-numbers-e99, -e100, -e146-e150).
     */
    @Test
    fun aSeasonOfOneHundredFiftyEpisodesNumbers() {
        launch()
        for ((name, number) in listOf("episode-numbers-e99" to 99, "episode-numbers-e100" to 100, "episode-numbers-e146-e150" to 150)) {
            compose.runOnUiThread {
                com.snacks.player.tv.ui.NavigatorProbe.current!!.push(com.snacks.player.tv.ui.Screen.Detail(800, com.snacks.player.tv.ui.EpisodeLanding(14_000 + number, 1, 801)))
            }
            repeat(15) { network(); settle(100) }
            quiet()
            assertEquals("on E$number", "episode S1 · E$number", focusLabel())
            shot(name)
            compose.runOnUiThread { com.snacks.player.tv.ui.NavigatorProbe.current!!.pop() }
            repeat(10) { network(); settle(100) }
        }
    }

    /** Trailer's question over the title page, Cancel current, then Open YouTube current (trailer-question-1, -2). */
    @Test
    fun theTrailersQuestion() {
        // The Fire TV YouTube app on the box (it answers the trailer's watch link): the page shows Trailer.
        val link = android.net.Uri.parse(com.snacks.player.tv.data.Trailers.watchUrl("Way9Dexny3w"))
        val watch = android.content.Intent(android.content.Intent.ACTION_VIEW, link).setPackage(com.snacks.player.tv.data.Trailers.PACKAGES.first())
        val app = android.content.pm.ResolveInfo().apply { activityInfo = android.content.pm.ActivityInfo().apply { packageName = watch.`package`; name = "Watch" } }
        org.robolectric.Shadows.shadowOf(ApplicationProvider.getApplicationContext<android.app.Application>().packageManager).addResolveInfoForIntent(watch, app)
        launch(item = 1)
        repeat(8) { if (focusLabel() != "Trailer") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on Trailer", "Trailer", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(400)
        assertTrue("the question", exists("trailer-dialog"))
        assertEquals("on Cancel", "dialog Cancel", focusLabel())
        shot("trailer-question-1")
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        shot("trailer-question-2")
    }

    /**
     * An episode row's quick menu (a long press): unwatched, then watched once its Mark as watched is chosen, and the row
     * with its check after (episode-menu-unwatched, episode-menu-watched, episode-row-watched).
     */
    @Test
    fun anEpisodeRowsQuickMenu() {
        launch(item = 20)
        repeat(8) { if (!focusLabel().startsWith("episode ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("on the first episode", "episode S1 · E1", focusLabel())
        hold(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 12)
        settle(600)
        assertEquals("its menu, on Play", "menu Play", focusLabel())
        shot("episode-menu-unwatched")
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        repeat(10) { network(); settle(100) }
        quiet()
        hold(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 12)
        settle(600)
        shot("episode-menu-watched")
        back()
        settle(600)
        shot("episode-row-watched")
    }

    @Test
    fun aSongAndAnAlbumOfferTheSameQueueChoices() {
        launch(item = 40)
        quiet()
        for ((target, name) in listOf("Queue" to "album-queue", "Opening" to "song-queue")) {
            assertTrue("focus on $target", focusOnText(target))
            if (target == "Queue") key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            else hold(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 3)
            settle(500)
            menuShape("menu-panel")
            val choices = compose.onAllNodes(hasAnyAncestor(hasTestTag("menu-panel")) and hasClickAction())
                .fetchSemanticsNodes().sortedBy { it.boundsInRoot.top }
                .map { it.config[SemanticsProperties.Text].joinToString { text -> text.text } }
            assertEquals(listOf("Play next", "Add to queue"), choices)
            shot(name)
            back()
        }
    }

    @Test
    fun theTitleAndAlbumMoreMenus() {
        launch(item = 1)
        repeat(8) { if (focusLabel() != "More") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on More", "More", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(400)
        menuShape("menu-panel")
        // Nothing of the button's own shows from behind its menu (its caption, "More", under it while it is current).
        if (checks) assertTrue("the More caption is not drawn behind the menu", compose.onAllNodes(androidx.compose.ui.test.hasText("More"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isEmpty())
        shot("title-more-1")
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        shot("title-more-2")
        leave()
        launch(item = 40)
        repeat(8) { if (focusLabel() != "More") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        assertEquals("on the album's More", "More", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(400)
        menuShape("menu-panel")
        shot("album-more-1")
    }

    /**
     * The player's Quality menu in Direct Play (the file itself) and in a repackaged stream: the Auto row shows its label
     * (and its check when chosen) with no sentence under it; the other rows' hints stay ("The file as it is").
     * (SNACKS_POPUP_SHOTS: player-quality-direct, player-quality-repackaged.)
     */
    @Test
    fun thePlayersQualityMenuInDirectPlayAndRepackaged() {
        for (direct in listOf(true, false)) {
            launch(item = 1, play = true) {
                if (direct) {
                    directFile = PopupLookTest::class.java.getResourceAsStream("/media/pgs-look.mkv")!!.readBytes()
                    directSeconds = 58.0
                }
            }
            settle(1500)
            assertTrue("the player is up", startedWithItsOwnQualities())
            key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            repeat(7) { if (!focusLabel().startsWith("Quality")) key(AndroidKeyEvent.KEYCODE_DPAD_LEFT, 150) }
            repeat(7) { if (!focusLabel().startsWith("Quality")) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 150) }
            assertTrue("on Quality (${focusLabel()})", focusLabel().startsWith("Quality"))
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            settle(500)
            val how = if (direct) "direct" else "repackaged"
            val texts = compose.onAllNodes(hasAnyAncestor(hasTestTag(com.snacks.player.tv.ui.MENU_PANEL_TAG)), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false)
                .flatMap { node -> node.config.getOrNull(SemanticsProperties.Text).orEmpty().map { it.text } }
            println("PopupLook: the Quality menu, $how: $texts")
            if (checks) {
                assertTrue("$how: the Auto row (${texts})", texts.any { it.startsWith("Auto") })
                assertTrue("$how: no sentence under Auto (${texts})", texts.none { it == "Steps down if the connection can't keep up" || it == "Adjusts to your network" })
                if (direct) assertTrue("direct: the original's hint stays (${texts})", texts.contains("The file as it is"))
            }
            shot("player-quality-$how")
            back()
            settle(500)
            leave()
        }
    }

    @Test
    fun thePlayersMenusUpNextAndError() {
        launch(item = 1, play = true)
        settle(1500)
        assertTrue("the player is up", started())
        // The controls, then along to each menu's button.
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        if (checks) assertTrue("the timeline shows with no menu open", timelineDrawnBesideMenu())
        for (name in listOf("Audio", "Subtitles", "Quality", "Speed")) {
            repeat(7) { if (!focusLabel().startsWith(name)) key(AndroidKeyEvent.KEYCODE_DPAD_LEFT, 150) }
            repeat(7) { if (!focusLabel().startsWith(name)) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 150) }
            if (!focusLabel().startsWith(name)) { println("PopupLook: no $name button (${focusLabel()})"); continue }
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            settle(500)
            menuShape("menu-panel", inPlace = true)
            // Nothing of the timeline (its line, its times) shows past the menu's edges: it has faded out under it.
            if (checks) assertTrue("$name: no part of the timeline drawn past the menu", !timelineDrawnBesideMenu())
            shot("player-${name.lowercase()}-1")
            key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            shot("player-${name.lowercase()}-2")
            back()
            settle(500)
            if (checks) assertTrue("$name closed: the timeline back", timelineDrawnBesideMenu())
        }
        leave()
        // A title the server will not play: the player's error.
        launch(item = 4, play = true)
        settle(1500)
        shot("player-error")
        leave()
        // Up Next (on its own: the test stream never reaches an episode's end).
        upNextAlone()
        shot("up-next-1")
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        shot("up-next-2")
        alone.value = null
    }

    /**
     * Subtitles stay clear of the player's controls as they fade out: the lift over them (rememberCueLift) holds while any
     * of the controls shows, and only once they are gone settles down, over their own fade time and ease. Frame by frame,
     * from the controls going: while their fade is above 0 the lift is whole; then it comes down to 0 within the 200 ms.
     */
    @Test
    fun subtitlesStayClearOfTheControlsAsTheyFadeOut() {
        val shownNow = mutableStateOf(true)
        var fade: androidx.compose.animation.core.Animatable<Float, androidx.compose.animation.core.AnimationVector1D>? = null
        var lift: androidx.compose.runtime.State<Float>? = null
        alone.value = {
            val controlsFade = androidx.compose.runtime.remember { androidx.compose.animation.core.Animatable(0f) }
            val cueLift = com.snacks.player.tv.ui.player.rememberCueLift(shownNow.value, controlsFade)
            com.snacks.player.tv.ui.player.KeptControls(shownNow.value, Modifier, controlsFade) { androidx.compose.foundation.layout.Box(Modifier.fillMaxSize()) }
            androidx.compose.runtime.SideEffect {
                fade = controlsFade
                lift = cueLift
            }
        }
        settle(600)
        assertEquals("the controls up, the subtitles lifted", 1f to 1f, fade!!.value to lift!!.value)
        shownNow.value = false
        val frames = ArrayList<Pair<Float, Float>>()
        repeat(40) {
            settle(16)
            frames += fade!!.value to lift!!.value
        }
        alone.value = null
        println("The controls going, a frame each (their fade, the subtitles' lift): $frames")
        val overlapping = frames.filter { (shown, lifted) -> shown > 0f && lifted < 1f }
        assertTrue("never down while any of the controls shows: $overlapping", overlapping.isEmpty())
        val gone = frames.indexOfFirst { it.first <= 0f }
        val down = frames.indexOfFirst { it.second <= 0f }
        assertTrue("the controls gone, then the subtitles down within their 200 ms ($gone, $down: $frames)", gone >= 0 && down > gone && down - gone <= 14)
    }

    /**
     * A PGS cue from the file itself (Direct Play, pgs-look.mkv: "PGS SUBTITLE" in white with a black outline, placed by
     * the disc at 741, 900 on a 1920 × 1080 plane): the player decodes it where the disc places it and at its own size; the
     * app draws that decoded picture there pixel for pixel (at rest, drawn as the player draws it); and a shot of it with
     * the controls up.
     */
    @Test
    fun aPgsCueFromTheFile() {
        launch(item = 1, play = true) {
            directFile = PopupLookTest::class.java.getResourceAsStream("/media/pgs-look.mkv")!!.readBytes()
            directSeconds = 58.0
            embeddedTracks = true
            sidecarChosen = false
            busyEveryThird = false
        }
        fun model(): com.snacks.player.tv.ui.player.PlayerViewModel? {
            val store = com.snacks.player.tv.ui.NavigatorProbe.current?.top?.viewModelStore ?: return null
            return store.keys().mapNotNull { store[it] as? com.snacks.player.tv.ui.player.PlayerViewModel }.firstOrNull()
        }
        repeat(40) { if (model()?.state?.value?.subtitles?.any { it.id == "e0" } != true) settle(100) }
        val vm = model()!!
        compose.runOnUiThread { vm.selectSubtitle("e0") }
        fun picture() = vm.state.value.cues.filterIsInstance<com.snacks.player.tv.playback.ShownCue.Picture>().firstOrNull()
        // The player decodes the file's cue (shown 1–4 s, 6–9 s, … every 5 s): at 6.5 s, inside the second. (A seek there:
        // the player's clock in a full run of this class is no guide to when a cue shows.)
        repeat(40) { if (vm.player.currentTracks.groups.none { it.type == androidx.media3.common.C.TRACK_TYPE_TEXT && it.isSelected }) settle(100) }
        compose.runOnUiThread { vm.player.seekTo(6_500) }
        repeat(400) { if (picture() == null) settle(50) }
        val decoded = picture()
        assertTrue("a PGS picture from the file (${vm.state.value.cues}, at ${vm.player.currentPosition} ms)", decoded != null)
        assertEquals("placed where the disc places it", 741 to 900, Math.round(decoded!!.left * 1920) to Math.round(decoded.top * 1080))
        assertEquals("at its own size", 438 to 48, decoded.bitmap.width to decoded.bitmap.height)
        // With the controls up (a key), the next time the cue shows: the shot for the coordinator. (The player's clock runs
        // ahead of the test's in a full run, so this shot may fall between cues; nothing is asserted on it.)
        val keyAt = SystemClock.uptimeMillis()
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 300)
        repeat(60) { if (picture() == null) settle(50) }
        if (picture() != null) shot("player-pgs-controls")
        // The controls going away (they hide 5 s after the last key, fading over 200 ms): the cue held over them until they
        // are gone, then settling down, frame by frame (16 ms) from just before the hide.
        while (SystemClock.uptimeMillis() - keyAt < 4_850) settle(50)
        repeat(30) { n ->
            if (shots != null) screen("player-pgs-controls-going-${n + 1}", settleMs = 0)
            settle(16)
        }
        shot("player-pgs-controls-gone")
        leave()
        // The same decoded picture drawn as the player draws it, over a black picture, at rest: pixel for pixel the bitmap.
        alone.value = { androidx.compose.foundation.layout.Box(Modifier.fillMaxSize().background(androidx.compose.ui.graphics.Color.Black)) { com.snacks.player.tv.ui.player.SubtitlePictures(listOf(decoded), 0f) } }
        settle(300)
        val rest = screen("player-pgs-rest")
        var opaque = 0
        var differ = 0
        for (y in 0 until decoded.bitmap.height) for (x in 0 until decoded.bitmap.width) {
            val source = decoded.bitmap.getPixel(x, y)
            if (source ushr 24 != 0xFF) continue
            opaque++
            if (rest.getPixel(741 + x, 900 + y) != source) differ++
        }
        println("PopupLook: PGS at 741, 900, ${decoded.bitmap.width} x ${decoded.bitmap.height}: $opaque opaque pixels, $differ drawn differently")
        assertTrue("its opaque pixels drawn ($opaque)", opaque > 1000)
        assertEquals("pixel for pixel the decoded bitmap", 0, differ)
        // With the controls up: risen whole so its foot clears the words' line over the controls (1080 − 7 % − 120 dp =
        // 764.4 px), the same pixels; a picture placed high (a sign, at 10 %) stays where the file put it.
        val line = 1080f - (1080f * 0.07f + 240f)
        val sign = com.snacks.player.tv.playback.ShownCue.Picture(decoded.bitmap, decoded.left, 0.1f, decoded.width, decoded.height)
        alone.value = { androidx.compose.foundation.layout.Box(Modifier.fillMaxSize().background(androidx.compose.ui.graphics.Color.Black)) { com.snacks.player.tv.ui.player.SubtitlePictures(listOf(decoded, sign), 0f, line) } }
        settle(300)
        val lifted = screen("player-pgs-lifted")
        val liftedTop = Math.round(900 - (900 + decoded.bitmap.height - line))
        fun drawnAt(screenshot: Bitmap, top: Int): Int {
            var off = 0
            for (y in 0 until decoded.bitmap.height) for (x in 0 until decoded.bitmap.width) {
                val source = decoded.bitmap.getPixel(x, y)
                if (source ushr 24 == 0xFF && screenshot.getPixel(741 + x, top + y) != source) off++
            }
            return off
        }
        println("PopupLook: PGS lifted to $liftedTop (line $line)")
        assertEquals("lifted whole, its foot on the line (top $liftedTop)", 0, drawnAt(lifted, liftedTop))
        assertEquals("the sign stays where the file put it", 0, drawnAt(lifted, 108))
        alone.value = null
    }

    /**
     * The Up Next card's buttons take Select: Play now starts the next episode (the player's playNext, as its countdown
     * running out does; the test stream never reaches an episode's end, so the countdown itself is not run here), Watch
     * credits dismisses the card. Right at the card's end stays on its last button.
     */
    @Test
    fun upNextsButtonsTakeSelect() {
        var playNow = 0
        var credits = 0
        upNextAlone(onPlayNow = { playNow++ }, onCredits = { credits++ })
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        assertEquals("Select on Play now", 1, playNow)
        assertEquals("nothing else", 0, credits)
        repeat(3) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        assertEquals("Right to Watch credits (and on past its end: still there), Select", 1, credits)
        assertEquals("Play now not again", 1, playNow)
        alone.value = null
    }

    /**
     * The Subtitles menu with image tracks, as a repackaged stream lists them (the desktop's names): "English (PGS)" with
     * its "Burned in" hint, a text and an image track of the same name (told apart by that hint), a "(Forced)" track; the
     * focused row on an image track, then on the forced one.
     */
    @Test
    fun theSubtitleMenuWithImageTracks() {
        launch(item = 1, play = true)
        settle(1500)
        assertTrue("the player is up", started())
        val navigator = com.snacks.player.tv.ui.NavigatorProbe.current!!
        val store = navigator.top.viewModelStore
        val vm = store.keys().mapNotNull { store[it] as? com.snacks.player.tv.ui.player.PlayerViewModel }.first()
        @Suppress("UNCHECKED_CAST")
        val flow = vm.javaClass.getDeclaredField("_state").apply { isAccessible = true }.get(vm) as kotlinx.coroutines.flow.MutableStateFlow<com.snacks.player.tv.ui.player.PlayerViewModel.State>
        compose.runOnUiThread {
            flow.value = flow.value.copy(
                subtitles = listOf(
                    com.snacks.player.tv.playback.MenuOption(null, "Off", true),
                    com.snacks.player.tv.playback.MenuOption("pgs1", "English (PGS)", false, hint = "Burned in"),
                    com.snacks.player.tv.playback.MenuOption("srt1", "English", false),
                    com.snacks.player.tv.playback.MenuOption("vob1", "English", false, hint = "Burned in"),
                    com.snacks.player.tv.playback.MenuOption("srt2", "English (Forced)", false),
                ),
            )
        }
        settle(300)
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        repeat(7) { if (!focusLabel().startsWith("Subtitles")) key(AndroidKeyEvent.KEYCODE_DPAD_LEFT, 150) }
        repeat(7) { if (!focusLabel().startsWith("Subtitles")) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 150) }
        assertTrue("on the Subtitles button (${focusLabel()})", focusLabel().startsWith("Subtitles"))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(500)
        menuShape("menu-panel", inPlace = true)
        // Down to "English (PGS)", the first image track.
        repeat(6) { if (!focusedText().contains("English (PGS)")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on English (PGS) (${focusedText()})", focusedText().contains("English (PGS)"))
        assertTrue("its hint shows (${focusedText()})", focusedText().contains("Burned in"))
        shot("player-subtitles-image-1")
        // Down twice: the image track named English, then the forced one.
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertTrue("on the image English (${focusedText()})", focusedText().contains("Burned in"))
        shot("player-subtitles-image-2")
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        assertTrue("on the forced track (${focusedText()})", focusedText().contains("(Forced)"))
        shot("player-subtitles-forced")
        back()
        leave()
    }

    /** The top bar's avatar at rest, and focused (the bar's white platter round it): drawings for the coordinator. */
    @Test
    fun theTopBarsAvatarAtRestAndFocused() {
        launch()
        settle(1500)
        shot("bar-avatar-rest")
        repeat(3) { key(AndroidKeyEvent.KEYCODE_DPAD_UP, 200) }
        repeat(12) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 150) }
        settle(600)
        println("PopupLook: the avatar focused at ${focusedBounds()}")
        shot("bar-avatar-focused")
        leave()
    }

    /**
     * A big title over two lines breaks balanced: Now Playing's "Compilation Song 2", where it wraps, sets "Compilation" over
     * "Song 2", never "Compilation Song" over a lone "2" (on one line where it fits). And the queue's playing row is marked
     * by its cover's bars, the platter and lift focus's alone: drawings with focus on the controls (the playing row at rest),
     * on the playing row, and on the row after it.
     */
    @Test
    fun nowPlayingsTitleBreaksBalancedAndItsQueueMarksThePlayingRow() {
        launch(item = 40, play = true, opening = "Compilation Song 2")
        settle(1500)
        assertEquals("Now Playing", com.snacks.player.tv.ui.Screen.NowPlaying, com.snacks.player.tv.ui.NavigatorProbe.current?.top?.screen)
        // (Its first track, paused: the test's tracks do not play, and the album would move on through them meanwhile.)
        compose.runOnUiThread { shown.value?.music?.let { music -> music.skipTo(0); music.pause() } }
        settle(1500)
        shot("now-playing-two-lines")
        val title = compose.onAllNodes(androidx.compose.ui.test.hasText("Compilation Song 2"), useUnmergedTree = true).fetchSemanticsNodes()
            .maxByOrNull { it.boundsInRoot.height }
        assertTrue("the title shown", title != null)
        val layouts = ArrayList<androidx.compose.ui.text.TextLayoutResult>()
        title!!.config.getOrNull(androidx.compose.ui.semantics.SemanticsActions.GetTextLayoutResult)?.action?.invoke(layouts)
        val layout = layouts.first()
        val lines = (0 until layout.lineCount).map { layout.layoutInput.text.text.substring(layout.getLineStart(it), layout.getLineEnd(it)).trim() }
        println("Now Playing's title at ${System.getenv("SNACKS_TEXT_SIZE") ?: "the default size"}: $lines")
        val balanced = lines == listOf("Compilation Song 2") || lines == listOf("Compilation", "Song 2")
        // The playing row at rest (focus on the controls), then focused (Right into the queue lands on it), then the next.
        shot("queue-playing-at-rest")
        repeat(8) { if (!focusInQueue()) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 200) }
        assertTrue("in the queue", focusInQueue())
        settle(600)
        shot("queue-playing-focused")
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        settle(600)
        shot("queue-other-focused")
        val bars = compose.onAllNodes(hasTestTag("playing-bars"), useUnmergedTree = true).fetchSemanticsNodes().size
        leave()
        if (checks) {
            assertTrue("one line, or two balanced: Compilation / Song 2 ($lines)", balanced)
            assertEquals("the playing row's bars, one set", 1, bars)
        }
    }

    /**
     * Now Playing's Shuffle and Repeat, off and on, with focus on them and without: on, each draws its glyph in the accent
     * (the deep accent on the white disc of focus, as the title page's My List and Watched), so its state shows either way.
     */
    @Test
    fun nowPlayingsShuffleAndRepeatShowWhetherTheyAreOn() {
        launch(item = 40, play = true)
        settle(1500)
        assertEquals("Now Playing", com.snacks.player.tv.ui.Screen.NowPlaying, com.snacks.player.tv.ui.NavigatorProbe.current?.top?.screen)
        // Pixels of the accent (on the white disc: the deep accent) inside the control with focus.
        fun accentInFocused(): Int {
            val at = focusedBounds() ?: return -1
            val image = screen("np-probe")
            val deep = com.snacks.player.tv.ui.Palette.AccentDeep
            val deepRed = Math.round(deep.red * 255)
            val deepGreen = Math.round(deep.green * 255)
            val deepBlue = Math.round(deep.blue * 255)
            var count = 0
            for (y in at.top.toInt().coerceAtLeast(0) until at.bottom.toInt().coerceAtMost(image.height)) for (x in at.left.toInt().coerceAtLeast(0) until at.right.toInt().coerceAtMost(image.width)) {
                val pixel = image.getPixel(x, y)
                val near = kotlin.math.abs(android.graphics.Color.red(pixel) - deepRed) +
                    kotlin.math.abs(android.graphics.Color.green(pixel) - deepGreen) +
                    kotlin.math.abs(android.graphics.Color.blue(pixel) - deepBlue)
                if (near < 60) count++
            }
            return count
        }
        // From Play: Left twice to Shuffle.
        repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_LEFT) }
        shot("np-shuffle-off-focused")
        if (checks) assertEquals("Shuffle off, focused: no accent", 0, accentInFocused())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        shot("np-shuffle-on-focused")
        if (checks) assertTrue("Shuffle on, focused: its glyph in the deep accent (${accentInFocused()})", accentInFocused() > 20)
        // Right to Repeat (Shuffle on, without focus).
        repeat(4) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        shot("np-shuffle-on-repeat-off-focused")
        if (checks) assertEquals("Repeat off, focused: no accent", 0, accentInFocused())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        shot("np-repeat-on-focused")
        if (checks) assertTrue("Repeat on, focused: its glyph in the deep accent (${accentInFocused()})", accentInFocused() > 20)
        key(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
        shot("np-shuffle-repeat-on")
        compose.runOnUiThread { shown.value?.music?.stop() }
    }

    /**
     * Search's recent searches longer than their line (eight long ones): at rest, the first chip whole at the line's start
     * and its far end feathered into the page; along it to its end and back, the chip with focus always wholly on, clear of
     * a feathered edge; and out of it to the keypad, the line back at its start.
     */
    @Test
    fun searchsRecentSearchesSlideAlongTheirLine() {
        val recents = (1..8).map { "A recent search, number $it of eight" }
        launch(screen = "search", prepare = { graph -> recents.forEach { graph.recentSearches().add(it) } })
        settle(500)
        assertTrue("the recent searches", exists("search-recents"))
        fun line() = compose.onAllNodes(hasTestTag("search-recents"), useUnmergedTree = true).fetchSemanticsNodes().first().boundsInRoot
        fun chips() = compose.onAllNodes(hasClickAction() and hasAnyAncestor(hasTestTag("search-recents")), useUnmergedTree = true).fetchSemanticsNodes().map { it.boundsInRoot }
        val feather = 28 * compose.activity.resources.displayMetrics.density
        fun focusedClear(what: String) {
            val room = line()
            val all = chips()
            val chip = focusedBounds()!!
            val slid = all.first().left < room.left - 0.5f
            val more = all.last().right > room.right + 0.5f
            val from = room.left + if (slid) minOf(feather, room.width / 4f) else 0f
            val to = room.right - if (more) minOf(feather, room.width / 4f) else 0f
            // (The chip with focus may grow a little in its focus look: its laid-out place is what slides.)
            val give = chip.width * 0.06f
            if (checks) assertTrue("$what: the chip with focus wholly on, clear of a feathered edge ($chip in $from..$to)", chip.left >= from - give && chip.right <= to + give)
        }
        shot("search-recents-rest")
        // Onto the first chip (the newest), then Right along to the last.
        assertTrue("on the first chip", focusOnText(recents.last()))
        settle(300)
        focusedClear("the first chip")
        repeat(recents.size - 1) { n ->
            key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 300)
            focusedClear("chip ${n + 2}")
        }
        assertTrue("on the last chip (${focusedText()})", focusedText().contains(recents.first()))
        shot("search-recents-end")
        repeat(recents.size - 1) { n ->
            key(AndroidKeyEvent.KEYCODE_DPAD_LEFT, 300)
            focusedClear("back left, chip ${recents.size - 1 - n}")
            if (n == 2) shot("search-recents-coming-back")
        }
        assertTrue("back on the first chip (${focusedText()})", focusedText().contains(recents.last()))
        shot("search-recents-back")
        // Out of the line: it rests at its start, its first chip whole.
        repeat(3) { if (exists("search-recents") && compose.onAllNodes(isFocused() and hasAnyAncestor(hasTestTag("search-recents")), useUnmergedTree = true).fetchSemanticsNodes().isNotEmpty()) key(AndroidKeyEvent.KEYCODE_DPAD_LEFT, 300) }
        settle(400)
        if (checks) assertEquals("left: back at its start", line().left, chips().first().left, 1f)
        shot("search-recents-left")
    }

    /**
     * The filter bar with a filter chosen: Clear (its close icon first, as the desktop's) stands level with the other
     * chips, their height and their line.
     */
    @Test
    fun theFilterBarsClearChipStandsLevelWithTheOthers() {
        launch()
        toBar()
        repeat(6) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        quiet()
        assertTrue("the Genre chip", focusOnText("Genre"))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(400)
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        repeat(4) { network(); settle(200) }
        quiet()
        assertTrue("Clear shows", compose.onAllNodes(androidx.compose.ui.test.hasText("Clear", substring = true), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty())
        shot("filter-bar-clear-rest")
        assertTrue("onto Clear", focusOnText("Clear"))
        settle(400)
        shot("filter-bar-clear-focused")
        assertTrue("back on the sort chip", focusOnText("A to Z"))
        settle(400)
        val chips = compose.onAllNodes(hasClickAction() and hasAnyAncestor(hasTestTag("page-chips")), useUnmergedTree = true).fetchSemanticsNodes().map { it.boundsInRoot }
        val clearText = compose.onAllNodes(androidx.compose.ui.test.hasText("Clear", substring = true) and hasAnyAncestor(hasTestTag("page-chips")), useUnmergedTree = true)
            .fetchSemanticsNodes().first().boundsInRoot
        val clear = chips.first { it.contains(clearText.center) }
        val others = chips.filter { it != clear }
        assertTrue("other chips (${chips.size})", others.isNotEmpty())
        // (Measured with focus on another chip: every chip at rest.)
        val heights = others.map { it.height }
        val tops = others.map { it.top }
        // Every chip's words on one baseline.
        val words = compose.onAllNodes(
            androidx.compose.ui.test.SemanticsMatcher.keyIsDefined(androidx.compose.ui.semantics.SemanticsActions.GetTextLayoutResult) and hasAnyAncestor(hasTestTag("page-chips")),
            useUnmergedTree = true,
        ).fetchSemanticsNodes().map { node ->
            val layouts = ArrayList<androidx.compose.ui.text.TextLayoutResult>()
            node.config[androidx.compose.ui.semantics.SemanticsActions.GetTextLayoutResult].action?.invoke(layouts)
            val text = node.config.getOrNull(SemanticsProperties.Text)?.joinToString { it.text }.orEmpty()
            text to node.boundsInRoot.top + (layouts.firstOrNull()?.firstBaseline ?: 0f)
        }
        val baselines = words.map { it.second }
        if (checks) {
            assertEquals("Clear as tall as the others ($clear, $heights)", heights.first(), clear.height, 1f)
            assertEquals("Clear on their line ($clear, $tops)", tops.first(), clear.top, 1f)
            assertTrue("every chip's words on one baseline ($words)", baselines.max() - baselines.min() <= 0.5f)
        }
    }

    /**
     * Every grid's header with its longest filters chosen (Movies and TV Shows: the longest sort and a choice of every
     * filter; Music's sections: the longest sort; My List as it comes): the chips keep to a region of their own, from a
     * gap after the count to the page's right edge, never under the title or the count. A row too wide for it slides
     * within it as focus goes along, the chip with focus always whole, on to Clear and back to the first.
     * (SNACKS_POPUP_SHOTS: chips-TAB-rest, -clear, -left.)
     */
    @Test
    fun aGridHeadersChipsKeepToARegionOfTheirOwn() {
        launch()
        val longest = com.snacks.player.tv.data.LibraryFilters(
            sort = "added", genre = "Action & Adventure", decade = 1990, contentRating = "Not Rated", resolution = "4K", hdr = true, watched = "inProgress",
        )
        val density = compose.density.density
        val count = androidx.compose.ui.test.SemanticsMatcher("the grid's count") { node ->
            node.config.getOrNull(SemanticsProperties.Text)?.any { Regex("^\\d+ (movie|show|album|artist|title)s?$").matches(it.text) } == true
        }
        val seen = ArrayList<String>()
        fun inChips() = compose.onAllNodes(isFocused() and hasAnyAncestor(hasTestTag("page-chips")), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        // The chips' region after the count (its right padding, the page's, inside it); the chip with focus whole in it.
        fun holds(where: String) {
            settle(300)
            val chips = compose.onAllNodes(hasTestTag("page-chips"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).firstOrNull()
            val counted = compose.onAllNodes(count, useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).firstOrNull()?.boundsInRoot
            if (chips == null) {
                seen += "$where: no chips"
                return
            }
            val region = chips.boundsInRoot
            val inner = region.right - 48f * density
            val focused = if (inChips()) focusedBounds() else null
            seen += "$where: count to ${counted?.right?.toInt()}, chips ${region.left.toInt()}..${inner.toInt()}, focus ${focused?.let { "${it.left.toInt()}..${it.right.toInt()}" } ?: "-"}"
            if (!checks) return
            assertTrue("$where: the count shows (${seen.last()})", counted != null)
            assertTrue("$where: the chips' region starts a gap after the count (${seen.last()})", region.left >= counted!!.right + 16f * density - 1f)
            if (focused != null) assertTrue("$where: the chip with focus whole in the region (${seen.last()})", focused.left >= region.left - 0.5f && focused.right <= inner + 0.5f)
            // A side with more of the row beyond it is feathered (SlidingRow: 28 dp, at most a quarter of the room): the chip
            // with focus stands clear of it, wholly drawn.
            val boxes = compose.onAllNodes(hasClickAction() and hasAnyAncestor(hasTestTag("page-chips")), useUnmergedTree = true)
                .fetchSemanticsNodes(atLeastOneRootRequired = false).map { it.boundsInRoot }
            if (focused != null && boxes.isNotEmpty()) {
                val clear = minOf(28f * density, (inner - region.left) / 4f)
                if (boxes.minOf { it.left } < region.left - 0.5f) assertTrue("$where: the chip with focus clear of the feathered start (${seen.last()})", focused.left >= region.left + clear - 1f)
                if (boxes.maxOf { it.right } > inner + 0.5f) assertTrue("$where: the chip with focus clear of the feathered end (${seen.last()})", focused.right <= inner - clear + 1f)
            }
        }
        for ((tab, name) in listOf("Movies" to "movies", "TV Shows" to "tvshows", "Music" to "music", "My List" to "mylist")) {
            toBar()
            repeat(8) { if (focusedText() != tab) key(AndroidKeyEvent.KEYCODE_DPAD_LEFT, 120) }
            repeat(6) { if (focusedText() != tab) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 150) }
            assertEquals("on the $tab tab", tab, focusedText())
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            quiet()
            val filters = when (tab) {
                "Movies", "TV Shows" -> longest
                "Music" -> com.snacks.player.tv.data.LibraryFilters(sort = "added")
                else -> null
            }
            if (filters != null) {
                compose.runOnUiThread { homeModel()!!.applyFilters(filters) }
                repeat(4) { network(); settle(200) }
                quiet()
            }
            toBar()
            holds("$tab at rest")
            shot("chips-$name-rest")
            if (tab == "Music") {
                compose.runOnUiThread { homeModel()!!.selectMusic("artist") }
                repeat(4) { network(); settle(200) }
                compose.runOnUiThread { homeModel()!!.applyFilters(com.snacks.player.tv.data.LibraryFilters(sort = "added")) }
                repeat(4) { network(); settle(200) }
                quiet()
                holds("Music's Artists at rest")
                shot("chips-music-artists-rest")
            }
            if (filters != longest) continue
            // Into the chips, along to Clear, then back to the first, each step whole.
            repeat(3) { if (!inChips()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
            assertTrue("$tab: in the chips (${focusedText()})", inChips())
            repeat(12) {
                if (!focusedText().contains("Clear")) {
                    key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
                    holds("$tab, Right to ${focusedText()}")
                }
            }
            assertTrue("$tab: on Clear (${focusedText()})", focusedText().contains("Clear"))
            shot("chips-$name-clear")
            repeat(12) {
                if (!focusedText().contains("Recently")) {
                    key(AndroidKeyEvent.KEYCODE_DPAD_LEFT)
                    holds("$tab, Left to ${focusedText()}")
                }
            }
            assertTrue("$tab: back on the first chip, the sort (${focusedText()})", focusedText().contains("Recently") && inChips())
            shot("chips-$name-left")
        }
        println("PopupLook: the grids' headers at ${System.getenv("SNACKS_TEXT_SIZE") ?: "medium"}:\n${seen.joinToString("\n")}")
    }

    /**
     * Settings' rows with choices open the app's menu hung from their value: every choice, the current one checked and
     * focused; Back closes it, focus back on the row, nothing changed. A choice made closes it and shows on the row. The two
     * switches (Autoplay next episode, Reduce motion) still turn over on Select. Subtitles set to Off shows "Off" in its
     * select box, never a switch. Every menu stays on the screen, below the top bar and above the foot, also the longest
     * with its last choice current. (SNACKS_POPUP_SHOTS: settings-menu-ROW, each menu open.)
     */
    @Test
    fun settingsRowsWithChoicesOpenTheirMenu() {
        launch(screen = "settings")
        quiet()
        val textSize = com.snacks.player.tv.data.SettingsOptions.label(com.snacks.player.tv.data.SettingsOptions.TEXT_SIZE, System.getenv("SNACKS_TEXT_SIZE") ?: "medium")
        val sections = listOf(
            "Playback" to listOf(
                Triple("Default quality", 6, "Auto"), Triple("Audio language", 20, "Original language"), Triple("Subtitles", 4, "Only for foreign audio"),
                Triple("Subtitle language", 20, "Same as audio"), Triple("Subtitle size", 4, "Medium"), Triple("Subtitle background", 3, "Shadow"),
                Triple("Subtitle colour", 2, "White"),
            ),
            "Interface" to listOf(Triple("Text size", 3, textSize)),
        )
        fun inMenu() = compose.onAllNodes(isFocused() and hasAnyAncestor(androidx.compose.ui.test.isPopup()), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        // Along the section's rows to [row] (the list scrolls with focus: a row off the screen is not composed yet).
        fun toRow(row: String): Boolean {
            fun on() = focusedText().split(", ").firstOrNull() == row
            repeat(14) { if (!on()) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 250) }
            repeat(14) { if (!on()) key(AndroidKeyEvent.KEYCODE_DPAD_UP, 250) }
            return on()
        }
        fun toSection(section: String) {
            assertTrue("the $section section", focusOnText(section))
            settle(400)
            key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT)
        }
        for ((section, rows) in sections) {
            toSection(section)
            for ((row, count, current) in rows) {
                assertTrue("on $row (${focusedText()})", toRow(row))
                settle(300)
                key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
                assertTrue("$row: its menu open", exists(com.snacks.player.tv.ui.MENU_PANEL_TAG) && inMenu())
                val choices = compose.onAllNodes(hasClickAction() and hasAnyAncestor(hasTestTag(com.snacks.player.tv.ui.MENU_PANEL_TAG)), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).size
                assertEquals("$row: every choice", count, choices)
                assertEquals("$row: focus on the current choice", "menu $current", focusLabel())
                keptOnScreen(row)
                shot("settings-menu-${row.lowercase().replace(' ', '-')}")
                back()
                settle(800)
                assertTrue("$row: closed by Back, focus back on the row (${focusedText()})", !inMenu() && focusedText().contains(row) && focusedText().contains(current))
            }
        }
        // The longest menu with its last choice current (Audio language, Turkish): opened again, it is on the screen and
        // that choice is focused, whole and in view (its rows scrolled down to it).
        toSection("Playback")
        assertTrue("on Audio language (${focusedText()})", toRow("Audio language"))
        settle(300)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
        repeat(24) { if (focusLabel() != "menu Turkish") key(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 120) }
        assertEquals("on Turkish", "menu Turkish", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(800)
        network()
        settle(400)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
        assertEquals("Audio language: focus on Turkish, its current choice", "menu Turkish", focusLabel())
        keptOnScreen("Audio language, Turkish current")
        shot("settings-menu-audio-language-last-current")
        back()
        settle(800)
        // A choice: Subtitles, Off. It shows in the select box (no switch), the menu closed, focus on the row.
        toSection("Playback")
        assertTrue("on Subtitles (${focusedText()})", toRow("Subtitles"))
        settle(300)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER, 600)
        repeat(4) { if (focusLabel() != "menu Off") key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("on Off", "menu Off", focusLabel())
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(800)
        network()
        settle(400)
        assertTrue("Subtitles reads Off in its select box (${focusedText()})", !inMenu() && focusedText().contains("Subtitles") && focusedText().contains("Off"))
        shot("settings-subtitles-off")
        // The switches turn over in place.
        assertTrue("on Autoplay next episode (${focusedText()})", toRow("Autoplay next episode"))
        settle(300)
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        settle(600)
        assertTrue("Autoplay: no menu, focus on its row (${focusedText()})", !inMenu() && focusedText().contains("Autoplay next episode"))
        leave()
    }

    /**
     * Now Playing started from an artist's Play, and Shuffle: "Playing from" names the artist (the desktop's context); the
     * cover is the song's own album's (asked for at Now Playing's size), and the line under the title has the album, as an
     * album's play has. (SNACKS_POPUP_SHOTS: now-playing-from-artist, now-playing-from-artist-shuffle.)
     */
    @Test
    fun nowPlayingFromAnArtistNamesThemAndShowsEachSongsAlbum() {
        for ((how, name) in listOf("Play" to "now-playing-from-artist", "Shuffle" to "now-playing-from-artist-shuffle")) {
            launch(item = 50)
            quiet()
            assertTrue("the artist's $how", focusOnText(how))
            val asked = fake!!.seen.size
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            settle(1500)
            assertEquals("$how: Now Playing", com.snacks.player.tv.ui.Screen.NowPlaying, com.snacks.player.tv.ui.NavigatorProbe.current?.top?.screen)
            val texts = compose.onAllNodes(androidx.compose.ui.test.SemanticsMatcher.keyIsDefined(SemanticsProperties.Text), useUnmergedTree = true)
                .fetchSemanticsNodes(atLeastOneRootRequired = false).map { it.config[SemanticsProperties.Text].joinToString { text -> text.text } to it.boundsInRoot }
            val from = texts.firstOrNull { it.first == "PLAYING FROM" }?.second
            val named = texts.firstOrNull { it.first == "The Band" && from != null && it.second.top >= from.bottom - 1f && it.second.top < from.bottom + 60f }
            val albumAsked = fake!!.seen.drop(asked).any { it.path.contains("artwork/x40") && it.path.contains("w=780") }
            println("PopupLook: Now Playing from the artist's $how: ${texts.take(8).map { it.first }}; the album's cover asked for: $albumAsked")
            if (checks) {
                assertTrue("$how: PLAYING FROM shows", from != null)
                assertTrue("$how: from the artist, The Band", named != null)
                assertTrue("$how: the album on the line under the title", texts.any { it.first.contains("·") && it.first.contains("First Album") })
                assertTrue("$how: the song's album's cover asked for", albumAsked)
            }
            shot(name)
            leave()
        }
    }

    /**
     * A lifted card's shadow goes with it as focus leaves it (Movies' first poster, then Right): every 16 ms frame drawn as
     * the renderer draws it (shadows included). The band beside the card that it gives back as it shrinks to rest (3 % of
     * its width each side, at mid-height): how much darker than at rest each frame, printed (drawings for the coordinator).
     * (SNACKS_POPUP_SHOTS: shadow-leave-NN, shadow-leave-rest.)
     */
    @Test
    fun aCardsShadowShrinksAndFadesWithItAsFocusLeavesIt() {
        launch()
        toBar()
        repeat(6) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        quiet()
        repeat(4) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        repeat(6) { key(AndroidKeyEvent.KEYCODE_DPAD_LEFT, 150) }
        assertTrue("on a poster (${focusLabel()})", focusLabel().startsWith("card "))
        settle(1000)
        val card = focusedBounds()!!
        val band = (card.width * 0.03f).coerceAtLeast(2f)
        val rows = (card.top + card.height * 0.4f).toInt() until (card.top + card.height * 0.6f).toInt()
        fun bandLuma(frame: Bitmap): Float {
            var sum = 0L
            var count = 0
            for (y in rows) for (side in listOf(card.left, card.right - band)) for (x in side.toInt() until (side + band).toInt()) {
                if (x < 0 || x >= frame.width || y < 0 || y >= frame.height) continue
                sum += luma(frame.getPixel(x, y))
                count++
            }
            return if (count == 0) 0f else sum.toFloat() / count
        }
        key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 0)
        val lumas = (1..30).map { n -> bandLuma(screen("shadow-leave-${"%02d".format(n)}", settleMs = 16)) }
        val rest = bandLuma(screen("shadow-leave-rest", settleMs = 1500))
        println("PopupLook: the band beside the card it left, darker than at rest by (luma, a frame each): ${lumas.map { "%.1f".format(rest - it) }}")
        leave()
    }

    /**
     * Home's footlight between two rows (Down, then Up; single presses, then held), the rail scrolling at the TV's speed:
     * no light travels, none is carried by the rail's scroll, none jumps. The light of the row left fades out where it is
     * while the new row's fades in at its card's resting place, from the same frame, the two together as bright as one
     * light throughout (within 0.7 and 1.15 of it, every frame); a held key never stacks lights. Every 16 ms: each light
     * drawn, its centre, its foot and its opacity (printed), and the screen drawn (SNACKS_POPUP_SHOTS: footlight-rows-MOVE-NN).
     */
    @Test
    fun theFootlightCrossfadesBetweenRows() {
        launch()
        quiet()
        repeat(6) { if (!focusLabel().startsWith("card ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on a row's card (${focusLabel()})", focusLabel().startsWith("card "))
        settle(1500)
        val probe = com.snacks.player.tv.ui.home.FootlightProbe
        // Each light drawn now: its centre, its foot and its opacity (a build with one light: that one, at full opacity).
        fun lightsNow(): Map<Int, FloatArray> {
            @Suppress("UNCHECKED_CAST")
            val all = runCatching { probe.javaClass.getDeclaredField("lights").apply { isAccessible = true }.get(probe) as Map<Int, FloatArray> }.getOrNull()
            if (all != null) return all.mapValues { it.value.copyOf() }
            val foot = runCatching { probe.javaClass.getDeclaredField("foot").apply { isAccessible = true }.getFloat(probe) }.getOrDefault(Float.NaN)
            return if (probe.x.isNaN()) emptyMap() else mapOf(0 to floatArrayOf(probe.x, foot, 1f))
        }
        val faults = ArrayList<String>()
        val strips = ArrayList<String>()
        fun one(value: Float) = "%.1f".format(value)
        // A move traced every 16 ms for [frames] frames, [step] sending each frame's keys (drawn when shots are wanted), then checked.
        fun traced(name: String, frames: Int, single: Boolean, step: (Int) -> Unit) {
            val before = lightsNow().keys
            val seen = ArrayList<Map<Int, FloatArray>>()
            val focusAt = ArrayList<String>()
            for (n in 0 until frames) {
                step(n)
                if (shots != null) screen("footlight-rows-$name-${"%02d".format(n)}", settleMs = 16) else settle(16)
                seen += lightsNow()
                focusAt += focusLabel()
            }
            strips += "$name, every 16 ms (light: x, foot, opacity):\n" + seen.mapIndexed { n, lights ->
                "  ${n * 16} ms: " + lights.entries.sortedBy { it.key }.joinToString("; ") { (id, at) -> "#$id ${one(at[0])}, ${one(at[1])}, ${"%.2f".format(at[2])}" } + "  (focus: ${focusAt[n].take(48)})"
            }.joinToString("\n")
            // No light travels: each one drawn where it was first drawn, while it shows.
            val firstAt = HashMap<Int, FloatArray>()
            seen.forEachIndexed { n, lights ->
                lights.forEach { (id, at) ->
                    val first = firstAt.getOrPut(id) { at }
                    if (at[2] > 0.02f && (kotlin.math.abs(at[0] - first[0]) > 1f || kotlin.math.abs(at[1] - first[1]) > 1f)) {
                        faults += "$name, ${n * 16} ms: light #$id moved from ${one(first[0])}, ${one(first[1])} to ${one(at[0])}, ${one(at[1])}"
                    }
                }
                // A crossfade: the lights together as bright as one light, within 0.7 and 1.15 of it, every frame (never a
                // blink, never stacked).
                val sum = lights.values.sumOf { it[2].toDouble() }
                if (sum > 1.15) faults += "$name, ${n * 16} ms: lights stacked (${lights.values.map { "%.2f".format(it[2]) }})"
                if (sum < 0.7) faults += "$name, ${n * 16} ms: the light dipped to ${"%.2f".format(sum)} (${lights.values.map { "%.2f".format(it[2]) }})"
            }
            if (single) {
                // The light it left only fades; the new one only rises; by the end, the new one alone at full opacity.
                fun opacities(id: Int) = seen.mapNotNull { it[id]?.get(2) }
                for (id in before) if (opacities(id).zipWithNext().any { (a, b) -> b > a + 0.01f }) faults += "$name: the light it left (#$id) came back up"
                val fresh = seen.flatMap { it.keys }.toSet() - before
                for (id in fresh) if (opacities(id).zipWithNext().any { (a, b) -> b < a - 0.01f }) faults += "$name: the new light (#$id) dipped"
                val last = seen.last()
                if (last.size != 1 || last.values.first()[2] < 0.99f || last.keys.first() in before) faults += "$name: after ${frames * 16} ms not the new light alone at full opacity (${last.entries.map { "#${it.key} ${"%.2f".format(it.value[2])}" }})"
            }
            settle(1200)
        }
        // A press: its key-down, its release a frame later. Held: the key-down and three repeats, three frames (~50 ms) apart.
        fun pressed(code: Int): (Int) -> Unit {
            val down = SystemClock.uptimeMillis()
            return { n -> if (n == 0) send(AndroidKeyEvent(down, down, AndroidKeyEvent.ACTION_DOWN, code, 0)) else if (n == 1) send(AndroidKeyEvent(down, down + 16, AndroidKeyEvent.ACTION_UP, code, 0)) }
        }
        fun held(code: Int, every: Int = 3): (Int) -> Unit {
            val down = SystemClock.uptimeMillis()
            return { n ->
                if (n % every == 0 && n <= every * 3) send(AndroidKeyEvent(down, down + n * 16L, AndroidKeyEvent.ACTION_DOWN, code, n / every, 0, 0, 0, if (n == every) AndroidKeyEvent.FLAG_LONG_PRESS else 0))
                if (n == every * 4) send(AndroidKeyEvent(down, down + n * 16L, AndroidKeyEvent.ACTION_UP, code, 0))
            }
        }
        // The rail scrolling at the TV's speed (its scroll over in about three frames; a test-only knob where the build has it).
        val knob = runCatching { Class.forName("com.snacks.player.tv.ui.ScrollSpeedProbe") }.getOrNull()
        val speed = knob?.let { k -> runCatching { k.getField("INSTANCE").get(null) }.getOrNull()?.let { instance -> k.methods.firstOrNull { it.name == "setSpec" }?.let { setter -> { spec: Any? -> setter.invoke(instance, spec); Unit } } } }
        speed?.invoke(androidx.compose.animation.core.tween<Float>(50))
        try {
            // From the first row (Continue watching: its own kind of card) down and back up.
            traced("down", 24, single = true, step = pressed(AndroidKeyEvent.KEYCODE_DPAD_DOWN))
            traced("up", 24, single = true, step = pressed(AndroidKeyEvent.KEYCODE_DPAD_UP))
            // Down from a card along its row (in its slot) to a row entered at its first card, and back up to it.
            traced("down-0", 1, single = false, step = pressed(AndroidKeyEvent.KEYCODE_DPAD_DOWN))
            repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 300) }
            settle(1200)
            traced("down-across", 24, single = true, step = pressed(AndroidKeyEvent.KEYCODE_DPAD_DOWN))
            traced("up-across", 24, single = true, step = pressed(AndroidKeyEvent.KEYCODE_DPAD_UP))
            // Held: repeats every 3 frames (~50 ms), 6 (~100 ms) and 9 (~150 ms).
            for (every in intArrayOf(3, 6, 9)) {
                traced("down-held-${every * 16}ms", every * 4 + 28, single = false, step = held(AndroidKeyEvent.KEYCODE_DPAD_DOWN, every))
                traced("up-held-${every * 16}ms", every * 4 + 28, single = false, step = held(AndroidKeyEvent.KEYCODE_DPAD_UP, every))
            }
        } finally {
            speed?.invoke(null)
        }
        println("PopupLook: the footlight between rows:\n${strips.joinToString("\n")}")
        if (checks) assertTrue("the footlight between rows:\n${faults.take(20).joinToString("\n")}", faults.isEmpty())
        leave()
    }

    /** Home's view model (the bottom of the stack). */
    private fun homeModel(): com.snacks.player.tv.ui.home.HomeViewModel? {
        val store = com.snacks.player.tv.ui.NavigatorProbe.current?.stack?.firstOrNull()?.viewModelStore ?: return null
        return store.keys().mapNotNull { store[it] as? com.snacks.player.tv.ui.home.HomeViewModel }.firstOrNull()
    }

    /**
     * An artist with no picture (the desktop's initials circle): on their page the header's circle shows the initials
     * whole and centred, no title and no glyph cut by it; their card in Music's Artists shows the initials too, the name
     * under the card.
     */
    @Test
    fun anArtistWithNoPictureShowsTheirInitials() {
        fun initialsWholeAndCentred(what: String) {
            if (!checks) return
            val arts = compose.onAllNodes(hasTestTag("initials"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false)
            assertTrue("$what: the initials art", arts.isNotEmpty())
            val letters = compose.onAllNodes(androidx.compose.ui.test.hasText("NB") and hasAnyAncestor(hasTestTag("initials")), useUnmergedTree = true)
                .fetchSemanticsNodes(atLeastOneRootRequired = false)
            assertTrue("$what: the letters NB", letters.isNotEmpty())
            val art = arts.first { it.boundsInRoot.contains(letters.first().boundsInRoot.center) }.boundsInRoot
            val box = letters.first().boundsInRoot
            // Inside the circle the art is clipped to: its inscribed square.
            val inset = art.width * (1f - 1f / kotlin.math.sqrt(2f)) / 2f
            assertTrue("$what: the letters inside the circle ($box in $art)", box.left >= art.left + inset - 1 && box.right <= art.right - inset + 1 && box.top >= art.top + inset - 1 && box.bottom <= art.bottom - inset + 1)
            assertEquals("$what: centred across", art.center.x, box.center.x, 1.5f)
            assertEquals("$what: centred down", art.center.y, box.center.y, 1.5f)
            assertTrue("$what: no title on the art", compose.onAllNodes(androidx.compose.ui.test.hasText("Nobody's Band") and hasAnyAncestor(hasTestTag("initials")), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isEmpty())
        }
        launch(item = 51)
        settle(800)
        initialsWholeAndCentred("the artist's page")
        shot("artist-no-picture")
        leave()
        launch()
        toBar()
        repeat(6) { if (focusedText() != "Music") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        quiet()
        assertTrue("Artists", focusOnText("Artists"))
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        repeat(4) { network(); settle(200) }
        quiet()
        initialsWholeAndCentred("the Artists grid")
        shot("artists-no-picture")
    }

    /**
     * A film's Cast & crew with people who have no picture (No Id, Ben Stiller) and one whose picture fails: each circle
     * shows the person's initials on their own hue, the artists' initials art.
     */
    @Test
    fun castAndCrewWithoutAPictureShowTheirInitials() {
        launch(item = 1)
        settle(800)
        repeat(4) { if (!focusLabel().startsWith("cast ")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertEquals("on the first of the cast", "cast Britt Lower", focusLabel())
        repeat(4) { network(); settle(200) }
        quiet()
        if (checks) {
            val letters = compose.onAllNodes(androidx.compose.ui.test.hasText("BS") and hasAnyAncestor(hasTestTag("initials")), useUnmergedTree = true)
                .fetchSemanticsNodes(atLeastOneRootRequired = false)
            assertTrue("Ben Stiller's initials in his circle", letters.isNotEmpty())
            // The long name under its circle, and its part: each cut to the words that fit and one "…", whole on its line.
            val cut = compose.onAllNodes(androidx.compose.ui.test.SemanticsMatcher.keyIsDefined(com.snacks.player.tv.ui.CutFrom), useUnmergedTree = true)
                .fetchSemanticsNodes(atLeastOneRootRequired = false).filter { it.config[com.snacks.player.tv.ui.CutFrom].startsWith("The Extraordinarily") }
            assertTrue("the long name and its part cut, and the titles under the posters below (${cut.map { it.config[SemanticsProperties.Text] }})", cut.size >= 2)
            val faults = cut.flatMap { cutFaults(it) }
            assertTrue("cleanly cut: $faults", faults.isEmpty())
        }
        // Britt Lower's picture (a real one in the test: a half-clear green pixel), looked for over up to 3 s of real time,
        // as the loader decodes on its own threads: a blank circle in a drawing is a picture still on its way.
        val portrait = compose.onAllNodes(androidx.compose.ui.test.hasContentDescription("Britt Lower"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false)
        assertTrue("Britt Lower's picture asked for", portrait.isNotEmpty())
        val middle = portrait.first().boundsInRoot.center
        fun drawnGreen(image: Bitmap): Boolean {
            val pixel = image.getPixel(middle.x.toInt(), middle.y.toInt())
            return android.graphics.Color.green(pixel) > android.graphics.Color.red(pixel) + 40 && android.graphics.Color.green(pixel) > android.graphics.Color.blue(pixel) + 40
        }
        val began = System.currentTimeMillis()
        var drawn = drawnGreen(screen("people-portrait", settleMs = 0))
        while (!drawn && System.currentTimeMillis() - began < 3000) {
            Thread.sleep(50)
            network()
            drawn = drawnGreen(screen("people-portrait", settleMs = 50))
        }
        println("PopupLook: Britt Lower's picture drawn $drawn after ${System.currentTimeMillis() - began} ms of real time")
        if (checks) assertTrue("Britt Lower's picture drawn", drawn)
        shot("people-no-picture")
    }

    /** Until [done], or [limitMs] of real time has passed (pictures load and fail on the loader's own threads): whether it came. */
    private fun withinRealTime(limitMs: Long = 3000, done: () -> Boolean): Boolean {
        val began = System.currentTimeMillis()
        while (!done() && System.currentTimeMillis() - began < limitMs) {
            Thread.sleep(50)
            network()
            settle(50)
        }
        return done()
    }

    /** Whether a node tagged [tag] (in the unmerged tree) shows [text]; any text when [text] is null. */
    private fun tagged(tag: String, text: String? = null): Boolean =
        compose.onAllNodes(hasTestTag(tag).let { if (text != null) it and androidx.compose.ui.test.hasText(text) else it }, useUnmergedTree = true)
            .fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()

    /** The Up Next card whose still will not load (a broken file): the designed card with the episode's name. */
    @Test
    fun anUpNextStillThatWillNotLoadShowsTheTitleCard() {
        upNextAlone(still = "x26")
        val named = withinRealTime { tagged("fallback-title", "Half Loop") }
        if (checks) assertTrue("the Up Next card, its still broken: the designed card with the episode's name", named)
        shot("up-next-still-broken")
        alone.value = null
    }

    /** The player's start whose title logo will not load (Zero Length's: an empty answer): the title's name instead. */
    @Test
    fun thePlayersStartLogoThatWillNotLoadShowsTheName() {
        launch(item = 3, play = true)
        val named = withinRealTime { tagged("start-name", "Zero Length") }
        if (checks) assertTrue("the player's start, its logo broken: the name", named)
        shot("player-start-logo-broken")
    }

    /**
     * An artist with no picture (Four Covers) whose page shows a mosaic of four album covers, the first broken: the
     * circle again, with the first cover, and that broken too: the initials.
     */
    @Test
    fun anArtistsMosaicWithACoverThatWillNotLoadShowsTheInitials() {
        launch(item = 52)
        val letters = withinRealTime {
            compose.onAllNodes(androidx.compose.ui.test.hasText("FC") and hasAnyAncestor(hasTestTag("initials")), useUnmergedTree = true)
                .fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()
        }
        if (checks) assertTrue("the mosaic with a broken cover: the circle, its first cover broken too: the initials", letters)
        shot("artist-mosaic-broken")
    }

    /** A Continue Watching tile whose picture loads and whose logo will not (a broken file): the title's name on it. */
    @Test
    fun aRailTilesLogoThatWillNotLoadShowsTheName() {
        launch(setup = { continueLogo = 'x' })
        val named = withinRealTime { tagged("tile-name") }
        if (checks) assertTrue("the tile, its logo broken: the name on it", named)
        shot("rail-tile-logo-broken")
    }

    /**
     * A show's episode rows: a still that will not load (episode 25's, a broken file) shows the cards' art with the film
     * glyph centred (artwork.js fallbackIcon), never a blank tile; its long title is cleanly cut.
     */
    @Test
    fun anEpisodeStillThatWillNotLoadShowsTheGlyph() {
        launch(item = 20)
        settle(800)
        repeat(8) { if (!focusLabel().startsWith("episode")) key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on an episode (${focusLabel()})", focusLabel().startsWith("episode"))
        // (Down past episode 25 to the one after it: its row in view, not current.)
        repeat(2) { key(AndroidKeyEvent.KEYCODE_DPAD_DOWN) }
        assertTrue("on the third episode (${focusLabel()})", focusLabel().startsWith("episode"))
        repeat(4) { network(); settle(200) }
        quiet()
        fun glyphs() = compose.onAllNodes(hasTestTag("fallback-glyph"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false)
        if (checks) {
            assertTrue("the broken still's glyph", glyphs().isNotEmpty())
            val cut = compose.onAllNodes(androidx.compose.ui.test.SemanticsMatcher.keyIsDefined(com.snacks.player.tv.ui.CutFrom), useUnmergedTree = true)
                .fetchSemanticsNodes(atLeastOneRootRequired = false)
            assertTrue("its long title cleanly cut: ${cut.flatMap { cutFaults(it) }}", cut.isNotEmpty() && cut.flatMap { cutFaults(it) }.isEmpty())
        }
        shot("episode-rows")
        // Its row current: the play disc in the glyph's place, not over it.
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        if (checks) assertTrue("the current row's play disc alone (glyphs ${glyphs().size})", glyphs().isEmpty())
        shot("episode-rows-current")
    }

    /**
     * What is wrong with a cut line [node] (CutText): its words not ending in one "…" after a letter (a space or a stop
     * before it), not the start of the words it stands for, or its last line wider than its box.
     */
    private fun cutFaults(node: androidx.compose.ui.semantics.SemanticsNode): List<String> {
        val whole = node.config.getOrNull(com.snacks.player.tv.ui.CutFrom) ?: return emptyList()
        val shown = node.config.getOrNull(SemanticsProperties.Text)?.joinToString { it.text }.orEmpty()
        val body = shown.removeSuffix("…")
        val faults = ArrayList<String>()
        if (!shown.endsWith("…") || body.contains('…')) faults += "\"$shown\": not one \"…\" at its end"
        if (body.lastOrNull()?.let { it.isWhitespace() || it in ".,;:·•-–—/([{&+|" } != false) faults += "\"$shown\": a space or a stop before its \"…\""
        if (!whole.startsWith(body)) faults += "\"$shown\": not the start of \"$whole\""
        val layouts = ArrayList<androidx.compose.ui.text.TextLayoutResult>()
        node.config.getOrNull(androidx.compose.ui.semantics.SemanticsActions.GetTextLayoutResult)?.action?.invoke(layouts)
        layouts.firstOrNull()?.let { layout ->
            val last = layout.lineCount - 1
            if (layout.didOverflowWidth || layout.getLineRight(last) > layout.size.width + 0.5f || layout.getLineLeft(last) < -0.5f) faults += "\"$shown\": past its box"
        }
        return faults
    }

    /**
     * Art that will not load is shown as art that is not there (artwork.js onError): The Band's picture broken, missing or
     * an empty answer, their initials; Dune's picture on its Continue Watching tile missing, the designed card with its
     * name. A picture that loads is drawn, with no letters over it: a blank tile in a drawing is a picture still on its way.
     */
    @Test
    fun artThatWillNotLoadShowsItsFallback() {
        for (token in listOf('x', 'b', 'e', 'p')) {
            launch(setup = { bandPicture = token })
            toBar()
            repeat(6) { if (focusedText() != "Music") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            quiet()
            assertTrue("Artists ($token)", focusOnText("Artists"))
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            // (Its picture asked for, answered and drawn, or failed.)
            repeat(12) { network(); settle(200) }
            quiet()
            val letters = compose.onAllNodes(androidx.compose.ui.test.hasText("TB") and hasAnyAncestor(hasTestTag("initials")), useUnmergedTree = true)
                .fetchSemanticsNodes(atLeastOneRootRequired = false)
            val card = compose.onAllNodes(androidx.compose.ui.test.hasContentDescription("The Band"), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false)
            assertTrue("The Band's card ($token)", card.isNotEmpty())
            val middle = card.first().boundsInRoot.center
            // (The test picture: a half-clear green pixel.)
            fun drawnGreen(image: Bitmap): Boolean {
                val pixel = image.getPixel(middle.x.toInt(), middle.y.toInt())
                return android.graphics.Color.green(pixel) > android.graphics.Color.red(pixel) + 40 && android.graphics.Color.green(pixel) > android.graphics.Color.blue(pixel) + 40
            }
            // Looked at again over up to 3 s of real time: the loader decodes on its own threads.
            val began = System.currentTimeMillis()
            var green = drawnGreen(screen("art-band-$token", settleMs = 0))
            while (!green && System.currentTimeMillis() - began < 3000) {
                Thread.sleep(50)
                network()
                green = drawnGreen(screen("art-band-$token", settleMs = 50))
            }
            println("PopupLook: The Band's picture '$token' after ${System.currentTimeMillis() - began} ms of real time")
            println("PopupLook: The Band's picture '$token': letters ${letters.size}, drawn $green, asked ${fake?.seen?.filter { "artwork/${token}50" in it.path }?.map { it.path + " auth=" + (it.authorization != null) }}")
            if (checks) {
                if (token == 'p') {
                    assertTrue("a picture that loads: no letters over it", letters.isEmpty())
                    assertTrue("a picture that loads: drawn", green)
                } else {
                    assertTrue("a picture that will not load ('$token'): the initials", letters.isNotEmpty())
                    assertTrue("a picture that will not load ('$token'): nothing of it drawn", !green)
                }
            }
            leave()
        }
        launch()
        repeat(8) { network(); settle(200) }
        quiet()
        val named = compose.onAllNodes(hasTestTag("fallback-title") and androidx.compose.ui.test.hasText("Dune: Part Two"), useUnmergedTree = true)
            .fetchSemanticsNodes(atLeastOneRootRequired = false)
        if (checks) assertTrue("Dune's Continue Watching tile, its picture missing: the designed card with its name", named.isNotEmpty())
        shot("art-rail-tile")
    }

    /**
     * Settings › Text size on every main screen (Small: the sizes as designed; Medium, the default; Large): at Medium and
     * Large no word is cut (ellipsized, or overflowing its box) that is not cut at Small, none spills out of its control,
     * and no two words overlap that do not at Small. At every size, a row's title ends at least [MIN_TRAILING_GAP_DP] short
     * of what trails it. Each screen drawn at each size (SNACKS_POPUP_SHOTS: text-SIZE-SCREEN).
     */
    @Test
    fun everyWordFitsAtEachTextSize() {
        val sizes = listOf("small", "medium", "large")
        val tooClose = ArrayList<String>()
        val found = sizes.associateWith { size ->
            LinkedHashMap<String, Set<String>>().also { seen ->
                visitMainScreens(size) { name ->
                    settle(300)
                    seen[name] = wordProblems()
                    tooClose += trailingFaults("$size, $name").map { "$size, $name: $it" }
                    shot("text-$size-$name")
                }
            }
        }
        val small = found.getValue("small")
        val worse = ArrayList<String>()
        for (size in listOf("medium", "large")) for ((name, problems) in found.getValue(size)) {
            val fresh = problems - small[name].orEmpty()
            println("PopupLook: text $size, $name: ${problems.size} cut/spilt/overlapping, ${fresh.size} not so at Small: $fresh")
            if (fresh.isNotEmpty()) worse += "$size, $name: $fresh"
        }
        val expected = listOf(
            "home", "home-stage-buttons", "home-dune-stage", "account-menu", "movies", "genre-menu", "movies-filtered", "music-albums", "music-artists",
            "film", "show", "album", "artist", "search", "search-results", "settings-profile", "settings-playback", "settings-interface",
            "settings-server", "settings-about", "player-controls", "player-subtitles", "now-playing", "picker", "up-next",
        )
        for (size in sizes) assertEquals("$size: every main screen visited", expected, found.getValue(size).keys.toList())
        println("PopupLook: the artist's initials, ${initialsHeights.entries.joinToString { "${it.key} ${it.value} px" }}")
        assertEquals("the artist's initials at every size (art: the same size)", 1, initialsHeights.values.map { Math.round(it) }.distinct().size)
        if (checks) assertTrue("words cut, spilling or overlapping that are not at Small:\n${worse.joinToString("\n")}", worse.isEmpty())
        println("PopupLook: ${cutsSeen.size} cut lines seen; faults: $cutProblems")
        if (checks) assertTrue("the stage's people line cut, as at every size (${cutsSeen.take(12)})", cutsSeen.any { it.startsWith("Dir. Ben Stiller") })
        if (checks) assertTrue("every truncation a clean cut:\n${cutProblems.joinToString("\n")}", cutProblems.isEmpty())
        // A row's title and what trails it (a song's time, a value, a hint, a ✓, a badge) never touch: at every size, its
        // words end at least the least of the app's gaps short of it. (Rows of each kind seen at every size: the album's
        // songs, the Now Playing queue, Settings' values, a menu's ✓.)
        println("PopupLook: a title against what trails it, the least gap (dp): ${trailingLeast.entries.joinToString { "${it.key} ${"%.1f".format(it.value)}" }}")
        for (size in sizes) for (name in listOf("album", "now-playing", "settings-interface", "player-subtitles")) {
            assertTrue("$size, $name: rows with something trailing their titles seen", trailingLeast.containsKey("$size, $name"))
        }
        if (checks) assertTrue("a title closer than $MIN_TRAILING_GAP_DP dp to what trails it:\n${tooClose.joinToString("\n")}", tooClose.isEmpty())
    }

    /** The artist's initials' height at each text size (everyWordFitsAtEachTextSize). */
    private val initialsHeights = LinkedHashMap<String, Float>()

    /** Lines cut that are not cleanly cut (wordProblems), and the words of every cut line seen. */
    private val cutProblems = LinkedHashSet<String>()
    private val cutsSeen = LinkedHashSet<String>()

    /** The least gap (dp) seen between a title and what trails it, by size and screen (trailingFaults). */
    private val trailingLeast = LinkedHashMap<String, Float>()

    /**
     * Each row's title against what trails it (RowTrailing: a time, a value, a hint, a ✓, a badge): every line of words
     * before it in its row, level with it, ends (where its glyphs end, not its box) at least [MIN_TRAILING_GAP_DP] short of it.
     */
    private fun trailingFaults(where: String): List<String> {
        val faults = ArrayList<String>()
        val density = compose.density.density
        fun words(node: SemanticsNode): String =
            node.config.getOrNull(com.snacks.player.tv.ui.CutFrom) ?: node.config.getOrNull(SemanticsProperties.Text)?.joinToString { it.text }.orEmpty()
        val texts = compose.onAllNodes(
            androidx.compose.ui.test.SemanticsMatcher.keyIsDefined(androidx.compose.ui.semantics.SemanticsActions.GetTextLayoutResult),
            useUnmergedTree = true,
        ).fetchSemanticsNodes(atLeastOneRootRequired = false)
        val marks = compose.onAllNodes(androidx.compose.ui.test.SemanticsMatcher.keyIsDefined(com.snacks.player.tv.ui.RowTrailing), useUnmergedTree = true)
            .fetchSemanticsNodes(atLeastOneRootRequired = false)
        for (mark in marks) {
            if (!mark.layoutInfo.isPlaced) continue
            val end = mark.boundsInRoot
            if (end.width <= 0f || end.height <= 0f) continue
            // Its row: the control it is on (else what holds it).
            val row = generateSequence(mark.parent) { it.parent }.firstOrNull { it.config.contains(androidx.compose.ui.semantics.SemanticsActions.OnClick) } ?: mark.parent ?: continue
            for (node in texts) {
                if (node.id == mark.id || !node.layoutInfo.isPlaced) continue
                val above = generateSequence(node.parent) { it.parent }.toList()
                if (above.none { it.id == row.id } || above.any { it.id == mark.id }) continue
                val box = node.boundsInRoot
                if (box.left >= end.left || box.bottom <= end.top || box.top >= end.bottom) continue
                val layouts = ArrayList<androidx.compose.ui.text.TextLayoutResult>()
                node.config[androidx.compose.ui.semantics.SemanticsActions.GetTextLayoutResult].action?.invoke(layouts)
                val layout = layouts.firstOrNull() ?: continue
                for (line in 0 until layout.lineCount) {
                    if (layout.getLineEnd(line) <= layout.getLineStart(line)) continue
                    if (box.top + layout.getLineBottom(line) <= end.top || box.top + layout.getLineTop(line) >= end.bottom) continue
                    val gap = (end.left - (box.left + layout.getLineRight(line))) / density
                    trailingLeast[where] = minOf(trailingLeast[where] ?: Float.MAX_VALUE, gap)
                    if (gap < MIN_TRAILING_GAP_DP - 0.5f / density) faults += "“${words(node)}” ends ${"%.1f".format(gap)} dp from “${words(mark).ifEmpty { "a mark" }}”"
                }
            }
        }
        return faults
    }

    /** The main screens at the text size [size], each settled in turn and named for [at]. */
    private fun visitMainScreens(size: String, at: (String) -> Unit) {
        val sized: (AppGraph) -> Unit = { graph -> graph.updateSettings { it.copy(textSize = size) } }
        fun open(item: Int? = null, play: Boolean = false, screen: String? = null, household: Boolean = false, prepare: (AppGraph) -> Unit = sized) {
            leave()
            launch(item, play, screen, household, prepare)
        }
        // Home: the stage and its rows; the account menu.
        open()
        at("home")
        // (Up from the rows: the stage's buttons.)
        key(AndroidKeyEvent.KEYCODE_DPAD_UP, 600)
        at("home-stage-buttons")
        // The tallest stage of the test titles (Dune: its logo, facts, time left, progress, overview and people) with the
        // bar showing: down into the rows, Right to its card, Up to the stage's buttons.
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN, 600)
        repeat(3) { if (!focusLabel().contains("Dune")) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 600) }
        key(AndroidKeyEvent.KEYCODE_DPAD_UP, 900)
        at("home-dune-stage")
        toBar()
        repeat(12) { key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 150) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        at("account-menu")
        // Movies: the grid, its chips, the Genre menu, a genre chosen (Clear).
        open()
        toBar()
        repeat(6) { if (focusedText() != "Movies") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        quiet()
        at("movies")
        if (focusOnText("Genre")) {
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            settle(400)
            at("genre-menu")
            key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            repeat(4) { network(); settle(200) }
            quiet()
            at("movies-filtered")
        }
        // Music: albums, then artists.
        open()
        toBar()
        repeat(6) { if (focusedText() != "Music") key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT) }
        key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
        quiet()
        at("music-albums")
        if (focusOnText("Artists")) {
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            repeat(4) { network(); settle(200) }
            quiet()
            at("music-artists")
        }
        leave()
        // A film's page and its More menu; a show's page; an album's; an artist's.
        open(item = 1)
        at("film")
        open(item = 20)
        at("show")
        open(item = 40)
        at("album")
        open(item = 51)
        at("artist")
        // (The artist's initials: art, the same size at every text size.)
        compose.onAllNodes(androidx.compose.ui.test.hasText("NB") and hasAnyAncestor(hasTestTag("initials")), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false)
            .firstOrNull()?.let { letters -> initialsHeights[size] = letters.boundsInRoot.height }
        // Search: the keypad and recent searches, then results.
        open(screen = "search", prepare = { graph -> sized(graph); listOf("dune", "a recent search, rather long").forEach { graph.recentSearches().add(it) } })
        at("search")
        if (focusOnText("dune")) {
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            repeat(6) { network(); settle(200) }
            quiet()
            at("search-results")
        }
        // Settings: each section.
        open(screen = "settings")
        for (section in listOf("Profile", "Playback", "Interface", "Server", "About")) {
            if (focusOnText(section)) {
                settle(400)
                at("settings-${section.lowercase()}")
            }
        }
        // The player's controls and its Subtitles menu.
        open(item = 1, play = true)
        settle(1500)
        // (The test stream's first frame never comes: the player is brought up as one does, its tracks with it.)
        started()
        settle(300)
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        at("player-controls")
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        repeat(7) { if (!focusLabel().startsWith("Subtitles")) key(AndroidKeyEvent.KEYCODE_DPAD_LEFT, 150) }
        repeat(7) { if (!focusLabel().startsWith("Subtitles")) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 150) }
        if (focusLabel().startsWith("Subtitles")) {
            key(AndroidKeyEvent.KEYCODE_DPAD_CENTER)
            settle(500)
            at("player-subtitles")
            back()
        }
        leave()
        // Now Playing.
        open(item = 40, play = true)
        settle(1500)
        at("now-playing")
        leave()
        // The profile picker and a PIN pad.
        open(household = true, prepare = { graph -> sized(graph); graph.auth.leaveProfile() })
        quiet()
        at("picker")
        leave()
        // The Up Next card.
        upNextAlone()
        val scale = com.snacks.player.tv.data.SettingsOptions.textScale(size)
        val card = alone.value
        alone.value = { androidx.compose.runtime.CompositionLocalProvider(com.snacks.player.tv.ui.LocalTextScale provides scale) { com.snacks.player.tv.ui.TextScaled { card?.invoke() } } }
        settle(500)
        at("up-next")
        alone.value = null
    }

    /**
     * Every word on screen (each window), with what is wrong with it: ellipsized, cut off (overflowing its box), spilling
     * out of the control it is on, or overlapping another word. Digits are written # (a server's port, a clock).
     */
    private fun wordProblems(): Set<String> {
        val problems = HashSet<String>()
        val nodes = compose.onAllNodes(
            androidx.compose.ui.test.SemanticsMatcher.keyIsDefined(androidx.compose.ui.semantics.SemanticsActions.GetTextLayoutResult),
            useUnmergedTree = true,
        ).fetchSemanticsNodes(atLeastOneRootRequired = false)
        // (Each word with its window: a menu's words over the page's are a window over another, not an overlap.)
        val placed = ArrayList<Triple<String, androidx.compose.ui.geometry.Rect, Int>>()
        for (node in nodes) {
            // (A cut line by the words it stands for, the same at every size.)
            val whole = node.config.getOrNull(com.snacks.player.tv.ui.CutFrom)
            val words = (whole ?: node.config.getOrNull(SemanticsProperties.Text)?.joinToString { it.text }.orEmpty()).replace(Regex("[0-9]"), "#")
            // (Only what is drawn: a list's item made ready ahead but not placed is not on the screen.)
            if (words.isBlank() || !node.layoutInfo.isPlaced) continue
            val layouts = ArrayList<androidx.compose.ui.text.TextLayoutResult>()
            node.config[androidx.compose.ui.semantics.SemanticsActions.GetTextLayoutResult].action?.invoke(layouts)
            val layout = layouts.firstOrNull() ?: continue
            // Every truncation is a clean cut (CutText): one "…" after the words that fit, whole in its box.
            if ((0 until layout.lineCount).any { layout.isLineEllipsized(it) }) {
                problems += "$words: ellipsized"
                cutProblems += "$words: ellipsized by the platform"
            }
            if (whole != null) {
                problems += "$words: ellipsized"
                cutsSeen += whole
                cutProblems += cutFaults(node)
            }
            if (layout.didOverflowHeight) problems += "$words: cut off below"
            if (layout.didOverflowWidth) problems += "$words: cut off at its side"
            val bounds = node.boundsInRoot
            if (bounds.width <= 0f || bounds.height <= 0f) continue
            var control = node.parent
            while (control != null && !control.config.contains(androidx.compose.ui.semantics.SemanticsActions.OnClick)) control = control.parent
            control?.boundsInRoot?.let { box ->
                if (bounds.top < box.top - 1 || bounds.bottom > box.bottom + 1 || bounds.left < box.left - 1 || bounds.right > box.right + 1) problems += "$words: spills out of its control"
            }
            // (A menu over the page covers what is under it: its words are compared with its own.)
            val menu = generateSequence(node) { it.parent }.firstOrNull { it.config.getOrNull(SemanticsProperties.TestTag) in MENU_TAGS }?.id ?: -1
            placed += Triple(words, bounds, generateSequence(node) { it.parent }.last().id * 100_000 + menu)
        }
        for (first in placed.indices) for (second in first + 1 until placed.size) {
            val (a, boxA, windowA) = placed[first]
            val (b, boxB, windowB) = placed[second]
            if (windowA != windowB) continue
            val overlap = boxA.intersect(boxB)
            if (overlap.width > 1f && overlap.height > 1f) problems += listOf(a, b).sorted().joinToString(" | ") + ": overlap"
        }
        return problems
    }

    @Test
    fun nowPlayingAndSettings() {
        launch(item = 40, play = true)
        settle(1500)
        shot("now-playing-1")
        key(AndroidKeyEvent.KEYCODE_DPAD_DOWN)
        shot("now-playing-2")
        // Into the queue (Right along the controls row): the focused row lifts on its platter, one clean opaque surface.
        repeat(8) { if (!focusInQueue()) key(AndroidKeyEvent.KEYCODE_DPAD_RIGHT, 200) }
        assertTrue("in the queue", focusInQueue())
        settle(600)
        if (checks) assertTrue("the focused queue row's platter is one even surface (${platterSpread()})", platterSpread() <= 3)
        shot("now-playing-queue-row")
        key(AndroidKeyEvent.KEYCODE_DPAD_UP)
        settle(600)
        if (checks && focusInQueue()) assertTrue("another queue row's platter is one even surface (${platterSpread()})", platterSpread() <= 3)
        shot("now-playing-queue-other-row")
        leave()
        launch(screen = "settings")
        shot("settings")
        // Each section in turn, focus on its item.
        for (section in listOf("Profile", "Playback", "Interface", "Server", "About")) {
            assertTrue("the $section item", focusOnText(section))
            settle(400)
            shot("settings-at-${section.lowercase()}")
        }
    }

    /* ---------------- The menus' one shape ---------------- */

    /**
     * The menu tagged [tag] (in any window): its rows (the clickable elements in it) one width and one left edge, the
     * panel its rows plus 6 dp each side, on screen. Skipped where the build has no such tag (an older build drawn for
     * comparison).
     */
    private fun menuShape(tag: String, inPlace: Boolean = tag != "menu-panel") {
        if (!checks) return
        val panels = compose.onAllNodes(hasTestTag(tag), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false)
        assertTrue("the $tag panel is there", panels.isNotEmpty())
        val panel = panels.last()
        val rows = compose.onAllNodes(hasClickAction() and hasAnyAncestor(hasTestTag(tag)), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false)
            .filter { it.boundsInRoot.height > 0f }
        assertTrue("the $tag has rows", rows.isNotEmpty())
        val px = compose.activity.resources.displayMetrics.density
        val widths = rows.map { it.boundsInRoot.width }
        val lefts = rows.map { it.boundsInRoot.left }
        assertTrue("$tag: every row one width ($widths)", widths.max() - widths.min() <= 1.5f)
        assertTrue("$tag: every row one left edge ($lefts)", lefts.max() - lefts.min() <= 1.5f)
        val inside = panel.boundsInRoot.width - widths.max()
        assertTrue("$tag: the panel is its rows plus 6 dp a side (${inside / px} dp)", kotlin.math.abs(inside - 12 * px) <= 2f)
        val row = rows.first().boundsInRoot
        assertTrue("$tag: rows start 6 dp in (${(row.left - panel.boundsInRoot.left) / px} dp)", kotlin.math.abs(row.left - panel.boundsInRoot.left - 6 * px) <= 2f)
        // Every label of a usual length whole (only one too long for the screen ends in an ellipsis).
        val labels = compose.onAllNodes(androidx.compose.ui.test.hasAnyAncestor(hasTestTag(tag)) and androidx.compose.ui.test.SemanticsMatcher.keyIsDefined(androidx.compose.ui.semantics.SemanticsActions.GetTextLayoutResult), useUnmergedTree = true)
            .fetchSemanticsNodes(atLeastOneRootRequired = false)
        assertTrue("$tag: its labels are there (${labels.size})", labels.size >= rows.size)
        labels.forEach { node ->
                val text = node.config.getOrNull(SemanticsProperties.Text)?.joinToString { it.text }.orEmpty()
                val layouts = ArrayList<androidx.compose.ui.text.TextLayoutResult>()
                node.config[androidx.compose.ui.semantics.SemanticsActions.GetTextLayoutResult].action?.invoke(layouts)
                val cut = layouts.firstOrNull()?.let { it.lineCount > 0 && (it.isLineEllipsized(0) || it.hasVisualOverflow) } ?: false
                if (text.length <= 40) assertTrue("$tag: \"$text\" shows whole", !cut)
            }
        // On screen (a menu in the page's own window; a menu window of its own is kept on screen by its placement).
        if (inPlace) {
            val root = compose.activity.window.decorView
            val b = panel.boundsInRoot
            assertTrue("$tag: on screen ($b)", b.left >= 0f && b.top >= 0f && b.right <= root.width && b.bottom <= root.height)
        }
    }

    /**
     * The in-place menu tagged [tag] hangs from the control that opened it ([anchor]): 8 dp below it, its start on the
     * control's start (or its end on the control's end: [endAligned], or when the start would run off the screen).
     */
    private fun hangsFrom(tag: String, anchor: androidx.compose.ui.geometry.Rect?, endAligned: Boolean) {
        if (!checks || anchor == null) return
        val panel = compose.onAllNodes(hasTestTag(tag), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).last().boundsInRoot
        val px = compose.activity.resources.displayMetrics.density
        assertTrue("$tag: 8 dp under its control (${(panel.top - anchor.bottom) / px} dp)", kotlin.math.abs(panel.top - anchor.bottom - 8 * px) <= 2f)
        val startOn = kotlin.math.abs(panel.left - anchor.left) <= 2f
        val endOn = kotlin.math.abs(panel.right - anchor.right) <= 2f
        assertTrue("$tag: hung from its control ($panel from $anchor)", if (endAligned) endOn else startOn || endOn)
    }

    private fun focusedBounds(): androidx.compose.ui.geometry.Rect? =
        compose.onAllNodes(isFocused()).fetchSemanticsNodes(atLeastOneRootRequired = false).lastOrNull()?.boundsInRoot

    /** The open menu's panel on the screen: its bounds in its own window's root, moved by where that window sits (as drawn). */
    private fun menuOnScreen(): androidx.compose.ui.geometry.Rect? {
        val node = compose.onAllNodes(hasTestTag(com.snacks.player.tv.ui.MENU_PANEL_TAG), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).lastOrNull() ?: return null
        val popup = windows().lastOrNull { it.javaClass.name.endsWith("PopupLayout") } ?: return null
        val params = popup.layoutParams as? android.view.WindowManager.LayoutParams ?: return null
        return node.boundsInRoot.translate(androidx.compose.ui.geometry.Offset(params.x.toFloat(), params.y.toFloat()))
    }

    /** The open Settings menu kept on the screen: below the top bar (66 dp), above the foot (24 dp), its current choice whole in it. */
    private fun keptOnScreen(what: String) {
        val panel = menuOnScreen()
        val screenHeight = compose.activity.window.decorView.height.toFloat()
        val px = compose.density.density
        val inner = compose.onAllNodes(hasTestTag(com.snacks.player.tv.ui.MENU_PANEL_TAG), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).lastOrNull()?.boundsInRoot
        val current = focusedBounds()
        println("PopupLook: $what's menu on the screen at $panel (the screen ${screenHeight.toInt()} high), its current choice $current in $inner")
        if (!checks) return
        assertTrue("$what: its menu found", panel != null && inner != null && current != null)
        assertTrue("$what: below the top bar and above the foot ($panel)", panel!!.top >= 66f * px - 1f && panel.bottom <= screenHeight - 24f * px + 1f)
        assertTrue("$what: its current choice whole in it ($current in $inner)", current!!.top >= inner!!.top - 1f && current.bottom <= inner.bottom + 1f)
    }

    /**
     * Whether any of the player's timeline (its line, its times) is drawn outside the open menu's panel (the whole of it
     * when no menu is open): the page drawn as the TV draws it, and in the timeline's place, outside the panel, a sharp
     * edge between neighbouring pixels (a line's, a letter's); faded out, only the smooth scrim is left there.
     */
    private fun timelineDrawnBesideMenu(): Boolean = drawnBesidePanel("player-timeline", "menu-panel")

    /** Whether anything of the element tagged [content] is drawn outside the panel tagged [panel] (all of it with no panel). */
    private fun drawnBesidePanel(content: String, panel: String): Boolean {
        val line = compose.onAllNodes(hasTestTag(content), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false)
            .lastOrNull()?.boundsInRoot ?: return false
        val menu = compose.onAllNodes(hasTestTag(panel), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false)
            .lastOrNull()?.boundsInRoot
        val decor = compose.activity.window.decorView
        val image = Bitmap.createBitmap(decor.width, decor.height, Bitmap.Config.ARGB_8888)
        drawn(decor, image)
        var sharpest = 0
        val y0 = line.top.toInt().coerceIn(0, image.height - 1)
        val y1 = line.bottom.toInt().coerceIn(y0 + 1, image.height)
        val x0 = line.left.toInt().coerceIn(0, image.width - 2)
        val x1 = line.right.toInt().coerceIn(x0 + 1, image.width - 1)
        // A margin round the panel (its soft shadow and corners are its own).
        val pad = 6f * compose.activity.resources.displayMetrics.density
        fun underMenu(x: Int, y: Int) = menu != null && x >= menu.left - pad && x <= menu.right + pad && y >= menu.top - pad && y <= menu.bottom + pad
        for (y in y0 until y1) {
            var last = -1
            for (x in x0..x1) {
                if (underMenu(x, y)) { last = -1; continue }
                val now = luma(image.getPixel(x, y))
                if (last >= 0) sharpest = maxOf(sharpest, kotlin.math.abs(now - last))
                last = now
            }
        }
        return sharpest > SHARP_EDGE
    }

    private fun focusInQueue(): Boolean = queueRow() != null

    /** The focused row of the Now Playing queue (the panel at the right), if focus is in it. */
    private fun queueRow(): androidx.compose.ui.geometry.Rect? {
        val focused = compose.onAllNodes(isFocused()).fetchSemanticsNodes(atLeastOneRootRequired = false).lastOrNull()?.boundsInRoot ?: return null
        val screen = compose.activity.window.decorView.width
        return focused.takeIf { it.left > screen * 0.7f }
    }

    /**
     * How uneven the focused queue row's platter is: the spread of brightness where only the platter is (its right edge
     * column and its bottom padding strip, inside the drawn rise), as the TV draws it with the lift's shadow under it.
     */
    private fun platterSpread(): Int {
        val row = queueRow() ?: return -1
        val decor = compose.activity.window.decorView
        val image = Bitmap.createBitmap(decor.width, decor.height, Bitmap.Config.ARGB_8888)
        drawn(decor, image)
        val px = compose.activity.resources.displayMetrics.density
        // The platter is drawn 3 dp higher than laid out (the rise); its content sits 6 dp in.
        val rise = 3 * px
        val values = ArrayList<Int>()
        val column = (row.right - 3 * px).toInt()
        for (y in (row.top - rise + 4 * px).toInt()..(row.bottom - rise - 4 * px).toInt()) values += luma(image.getPixel(column, y))
        val strip = (row.bottom - rise - 3 * px).toInt()
        for (x in (row.left + 4 * px).toInt()..(row.right - 4 * px).toInt()) values += luma(image.getPixel(x, strip))
        return values.max() - values.min()
    }

    /** The activity's window drawn as the TV draws it (shadows included). */
    private fun decorDrawn(): Bitmap {
        settle(500)
        val decor = compose.activity.window.decorView
        return Bitmap.createBitmap(decor.width, decor.height, Bitmap.Config.ARGB_8888).also { drawn(decor, it) }
    }

    /**
     * Focused Add profile ([lifted]) against the picker with it at rest ([rest]): the largest brightness difference inside
     * its circle as drawn (risen 3 dp, away from its dashes and its plus), and the most the page just outside it darkens.
     */
    private fun addProfileShadow(rest: Bitmap, lifted: Bitmap): Pair<Int, Int> {
        val tile = compose.onAllNodes(isFocused()).fetchSemanticsNodes().last().boundsInRoot
        val px = compose.activity.resources.displayMetrics.density
        val cx = tile.center.x
        val cy = tile.center.y - 3 * px
        val r = tile.width / 2f
        var inside = 0
        for (y in (cy - 0.75f * r).toInt()..(cy + 0.75f * r).toInt()) for (x in (cx - 0.75f * r).toInt()..(cx + 0.75f * r).toInt()) {
            val dx = x - cx
            val dy = y - cy
            if (dx * dx + dy * dy > 0.75f * r * 0.75f * r) continue
            // The plus, focused and at rest (3 dp lower, ×.9).
            if (kotlin.math.abs(dx) < 5 * px || kotlin.math.abs(dy) < 5 * px || kotlin.math.abs(dy - 3 * px) < 5 * px) continue
            inside = maxOf(inside, kotlin.math.abs(luma(lifted.getPixel(x, y)) - luma(rest.getPixel(x, y))))
        }
        // Just outside the circle (1 to 12 dp out, its lower half): no dash there either way.
        var darker = 0
        for (y in cy.toInt()..(cy + r + 12 * px).toInt()) for (x in (cx - r - 12 * px).toInt()..(cx + r + 12 * px).toInt()) {
            val d = kotlin.math.hypot(x - cx, y - cy)
            if (d < r + px || d > r + 12 * px) continue
            darker = maxOf(darker, luma(rest.getPixel(x, y)) - luma(lifted.getPixel(x, y)))
        }
        return inside to darker
    }

    /* ---------------- Drawing ---------------- */

    /** Every window drawn in its place (the activity's, then a menu's own), as the TV composes them: [name].png. */
    private fun shot(name: String) {
        if (shots == null) return
        screen(name)
    }

    /** The screen as the TV draws it (every window), saved as [name] when shots are wanted. */
    private fun screen(name: String, settleMs: Long = 500): Bitmap {
        val dir = shots
        settle(settleMs)
        val decor = compose.activity.window.decorView
        val full = Bitmap.createBitmap(decor.width.coerceAtLeast(1), decor.height.coerceAtLeast(1), Bitmap.Config.ARGB_8888)
        val canvas = Canvas(full)
        for (view in windows()) {
            if (view.width <= 0 || view.height <= 0) continue
            val image = Bitmap.createBitmap(view.width, view.height, Bitmap.Config.ARGB_8888)
            drawn(view, image)
            val params = view.layoutParams as? android.view.WindowManager.LayoutParams
            val x = if (view === decor) 0 else params?.x ?: 0
            val y = if (view === decor) 0 else params?.y ?: 0
            canvas.drawBitmap(image, x.toFloat(), y.toFloat(), null)
        }
        if (dir != null) File(dir, "$name.png").outputStream().use { full.compress(Bitmap.CompressFormat.PNG, 100, it) }
        println("PopupLook: $name (${focusLabel()})")
        return full
    }

    /** The view drawn as the TV's renderer draws it (shadows included), else by software. */
    private fun drawn(view: View, into: Bitmap) {
        try {
            val shooter = Class.forName("org.robolectric.shadows.HardwareRenderingScreenshot")
            val take = shooter.getDeclaredMethod("takeScreenshot", View::class.java, Bitmap::class.java).apply { isAccessible = true }
            take.invoke(null, view, into)
        } catch (failure: Throwable) {
            println("PopupLook: software draw for ${view.javaClass.simpleName} (${failure.cause ?: failure})")
            view.draw(Canvas(into))
        }
    }

    private fun windows(): List<View> {
        val global = Class.forName("android.view.WindowManagerGlobal").getMethod("getInstance").invoke(null)
        val field = global.javaClass.getDeclaredField("mViews").apply { isAccessible = true }
        @Suppress("UNCHECKED_CAST")
        return ArrayList(field.get(global) as List<View>).filter { it.isAttachedToWindow && it.visibility == View.VISIBLE }
    }

    /* ---------------- The player's end ---------------- */

    private fun newOption(id: String?, label: String, selected: Boolean) = com.snacks.player.tv.playback.MenuOption(id, label, selected)

    private fun newQuality(key: String, label: String, hint: String?, checked: Boolean, action: com.snacks.player.tv.playback.QualityAction?) = com.snacks.player.tv.playback.QualityRow(key, label, hint, checked, action)

    /** The player past its start-up as [started], its Quality menu the one its session makes (its own rows). */
    private fun startedWithItsOwnQualities(): Boolean {
        val navigator = com.snacks.player.tv.ui.NavigatorProbe.current ?: return false
        val store = navigator.top.viewModelStore
        val vm = store.keys().mapNotNull { store[it] as? com.snacks.player.tv.ui.player.PlayerViewModel }.firstOrNull() ?: return false
        compose.runOnUiThread {
            vm.javaClass.getDeclaredField("started").apply { isAccessible = true }.setBoolean(vm, true)
            vm.javaClass.getDeclaredMethod("refresh").apply { isAccessible = true }.invoke(vm)
        }
        settle(300)
        return true
    }

    /**
     * The player past its start-up (the test stream never shows a first frame): its own flag set, as a first frame sets
     * it, so the controls and their menus come up as on the TV.
     */
    private fun started(): Boolean {
        val navigator = com.snacks.player.tv.ui.NavigatorProbe.current ?: return false
        val store = navigator.top.viewModelStore
        val vm = store.keys().mapNotNull { store[it] as? com.snacks.player.tv.ui.player.PlayerViewModel }.firstOrNull() ?: return false
        // And the tracks a first frame brings (the test stream has none): two sound tracks, subtitles, the qualities.
        val option = ::newOption
        val quality = ::newQuality
        @Suppress("UNCHECKED_CAST")
        val flow = vm.javaClass.getDeclaredField("_state").apply { isAccessible = true }.get(vm) as kotlinx.coroutines.flow.MutableStateFlow<com.snacks.player.tv.ui.player.PlayerViewModel.State>
        compose.runOnUiThread {
            vm.javaClass.getDeclaredField("started").apply { isAccessible = true }.setBoolean(vm, true)
            vm.javaClass.getDeclaredMethod("refresh").apply { isAccessible = true }.invoke(vm)
            flow.value = flow.value.copy(
                audio = listOf(option("a0", "English · 5.1", true), option("a1", "English · Stereo", false), option("a2", "Director's commentary", false)),
                subtitles = listOf(option(null, "Off", true), option("s1", "English", false), option("s2", "English (SDH)", false), option("s3", "Spanish", false)),
                quality = listOf(quality("q-auto", "Auto", "1080p", true, null), quality("q-orig", "Original", "4K HDR · Direct Play", false, null), quality("q-1080", "1080p", "8 Mbps", false, null), quality("q-720", "720p", "4 Mbps", false, null)),
            )
        }
        settle(300)
        return true
    }

    /**
     * Up Next as the player places it (bottom right, 48 dp in) over a stand-in for the picture (the test stream never
     * plays to an episode's end), on its own: the next episode and a countdown.
     */
    private fun upNextAlone(onPlayNow: () -> Unit = {}, onCredits: () -> Unit = {}, still: String = "p26") {
        val server = FakeSnacks().also { fake = it }
        val library = AwkwardLibrary()
        server.media = library::answer
        val next = com.snacks.player.tv.api.Item(
            id = 26, type = "episode", title = "Half Loop", index = 2, parentIndex = 1, durationSeconds = 3240.0,
            artwork = com.snacks.player.tv.api.Artwork(thumb = "/api/media/v1/artwork/$still"),
        )
        val state = com.snacks.player.tv.ui.player.PlayerViewModel.State(next = next, countdown = 9)
        alone.value = {
            Box(Modifier.fillMaxSize().background(Brush.linearGradient(listOf(Color(0xFF2B3440), Color(0xFF0E1116))))) {
                com.snacks.player.tv.ui.player.UpNextCard(
                    server.base, state, onPlayNow = onPlayNow, onCredits = onCredits,
                    modifier = Modifier.align(Alignment.BottomEnd).padding(end = 48.dp, bottom = 48.dp),
                )
            }
        }
        repeat(40) { network(); settle(50) }
    }

    /* ---------------- The app and the remote ---------------- */

    private fun launch(
        item: Int? = null, play: Boolean = false, screen: String? = null, household: Boolean = false,
        prepare: (AppGraph) -> Unit = {}, opening: String = "Opening", setup: AwkwardLibrary.() -> Unit = {},
    ) {
        val library = AwkwardLibrary(opening).apply(setup)
        if (library.continueIds == null) library.continueIds = listOf(26, 1, 3)
        val server = FakeSnacks()
        fake = server
        server.clock = System.currentTimeMillis()
        if (household) {
            server.householdScoped = true
            server.users = listOf(FakeSnacks.user(1, "adult", "Household Adult", pin = false), FakeSnacks.user(2, "kid", "Household Kid", pin = true))
            server.pins = mapOf(2 to "1234")
        } else {
            server.householdScoped = false
            server.users = listOf(FakeSnacks.user(1, "adult", "Household Adult", pin = false))
        }
        server.home = { library.home() }
        // Every stream a playlist (the library's odd ones are missing): the player stays up, its controls and menus with it.
        // (Its segment never answers: the player waits on it, as on a slow link, rather than failing.)
        server.media = { seen ->
            when {
                seen.path.startsWith("/stream/") && seen.path.endsWith(".m3u8") ->
                    okhttp3.mockwebserver.MockResponse().setResponseCode(200).setHeader("Content-Type", "application/x-mpegURL")
                        .setBody("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:6\n#EXTINF:6.0,\nseg0.ts\n#EXT-X-ENDLIST\n")
                seen.path.startsWith("/stream/") -> okhttp3.mockwebserver.MockResponse().setSocketPolicy(okhttp3.mockwebserver.SocketPolicy.NO_RESPONSE)
                else -> library.answer(seen)
            }
        }
        val graph = AppGraph(ApplicationProvider.getApplicationContext(), MemoryStore())
        runBlocking {
            graph.auth.connect(server.base)
            graph.auth.signIn("adult", "correct horse")
        }
        // (SNACKS_TEXT_SIZE: every drawing at that text size, small, medium or large; else the default.)
        System.getenv("SNACKS_TEXT_SIZE")?.let { size -> graph.updateSettings { it.copy(textSize = size) } }
        prepare(graph)
        if (item != null || screen != null) DebugSignIn.pendingTitle.value = DebugSignIn.TitleRequest(null, item, play, false, screen, null)
        shown.value = graph
        repeat(30) { network(); settle(48) }
        quiet()
    }

    private fun exists(tag: String): Boolean =
        compose.onAllNodes(hasTestTag(tag), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()

    private fun toBar() = repeat(4) { if (!focusInBar()) key(AndroidKeyEvent.KEYCODE_DPAD_UP) }

    private fun focusInBar(): Boolean =
        compose.onAllNodes(isFocused() and hasAnyAncestor(hasTestTag("top-bar")), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).isNotEmpty()

    private fun key(code: Int, wait: Long = 400) {
        val down = SystemClock.uptimeMillis()
        send(AndroidKeyEvent(down, down, AndroidKeyEvent.ACTION_DOWN, code, 0))
        settle(16)
        send(AndroidKeyEvent(down, down + 60, AndroidKeyEvent.ACTION_UP, code, 0))
        repeat(4) { network(); settle(wait / 4) }
    }

    /** [code] held: its key-down repeated, as a remote sends it (what the activity lets through of a held Select), then the release. */
    private fun hold(code: Int, repeats: Int) {
        val down = SystemClock.uptimeMillis()
        for (repeat in 0..repeats) {
            if (SelectRepeats.passes(down = true, repeatCount = repeat)) {
                val flags = if (repeat == 1) AndroidKeyEvent.FLAG_LONG_PRESS else 0
                send(AndroidKeyEvent(down, down + repeat * 50L, AndroidKeyEvent.ACTION_DOWN, code, repeat, 0, 0, 0, flags))
            }
            settle(50)
        }
        send(AndroidKeyEvent(down, down + (repeats + 1) * 50L, AndroidKeyEvent.ACTION_UP, code, 0))
    }

    private fun send(event: AndroidKeyEvent) {
        if (event.action == AndroidKeyEvent.ACTION_DOWN) com.snacks.player.tv.ui.KeyActivity.count++
        val target = focusedNode() ?: compose.onAllNodes(isRoot())[0]
        try {
            target.performKeyPress(androidx.compose.ui.input.key.KeyEvent(event))
        } catch (lookup: AssertionError) {
            if (lookup.message?.startsWith("Failed") != true) throw lookup
        }
    }

    /** Back as MainActivity routes it: a menu's window dismisses itself; otherwise the activity's back dispatcher. */
    /** Back; [settled]: then time passes (otherwise as the remote and MainActivity send one right after another: counted, held a frame, then routed once a screen change is composed). */
    private fun back(settled: Boolean = true) {
        val popup = windows().lastOrNull { it.javaClass.name.endsWith("PopupLayout") }
        if (popup != null) {
            val down = SystemClock.uptimeMillis()
            popup.dispatchKeyEvent(AndroidKeyEvent(down, down, AndroidKeyEvent.ACTION_DOWN, AndroidKeyEvent.KEYCODE_BACK, 0))
            popup.dispatchKeyEvent(AndroidKeyEvent(down, down + 60, AndroidKeyEvent.ACTION_UP, AndroidKeyEvent.KEYCODE_BACK, 0))
        } else if (settled) {
            compose.activity.onBackPressedDispatcher.onBackPressed()
        } else {
            // Its key-down counted (as MainActivity counts it), held a frame, then its release, which MainActivity routes.
            com.snacks.player.tv.ui.KeyActivity.count++
            settle(16)
            var waited = 0
            while (com.snacks.player.tv.ui.ScreenChanges.pending && waited++ < 6) settle(16)
            compose.activity.onBackPressedDispatcher.onBackPressed()
        }
        if (settled) repeat(4) { network(); settle(100) }
    }

    private fun focusedNode(): SemanticsNodeInteraction? {
        val focused = compose.onAllNodes(isFocused())
        val count = focused.fetchSemanticsNodes(atLeastOneRootRequired = false).size
        return if (count > 0) focused[count - 1] else null
    }

    private fun focusedText(): String {
        val merged = compose.onAllNodes(isFocused()).fetchSemanticsNodes(atLeastOneRootRequired = false).lastOrNull() ?: return "nothing"
        merged.config.getOrNull(SemanticsProperties.Text)?.let { return it.joinToString { text -> text.text } }
        val unmerged = compose.onAllNodes(isFocused(), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false).lastOrNull()
        return unmerged?.let { textsUnder(it) }.orEmpty().joinToString()
    }

    private fun textsUnder(node: SemanticsNode): List<String> =
        node.config.getOrNull(SemanticsProperties.Text)?.map { it.text }.orEmpty() + node.children.flatMap { textsUnder(it) }

    /** Focus asked for on the element holding [text] (a setup step: the chips' keys differ by page). */
    private fun focusOnText(text: String): Boolean {
        val nodes = compose.onAllNodes(androidx.compose.ui.test.hasText(text, substring = true), useUnmergedTree = true).fetchSemanticsNodes(atLeastOneRootRequired = false)
        for (node in nodes) {
            var at: SemanticsNode? = node
            while (at != null && !at.config.contains(androidx.compose.ui.semantics.SemanticsActions.RequestFocus)) at = at.parent
            val action = at?.config?.getOrNull(androidx.compose.ui.semantics.SemanticsActions.RequestFocus)?.action ?: continue
            compose.runOnUiThread { action() }
            settle(300)
            return true
        }
        return false
    }

    private fun focusLabel(): String = runCatching { File(compose.activity.filesDir, "focus.txt").readText() }.getOrDefault("")

    private fun quiet() {
        var still = 0
        var rounds = 0
        while (still < 4 && rounds++ < 40) {
            val before = fake!!.answered.get()
            network()
            settle(150)
            still = if (fake!!.answered.get() == before) still + 1 else 0
        }
        settle(600)
    }

    private fun settle(ms: Long) {
        var left = ms
        while (left > 0) {
            val step = minOf(16L, left)
            compose.mainClock.advanceTimeBy(step)
            shadowOf(Looper.getMainLooper()).idleFor(Duration.ofMillis(step))
            refocusAsTheTvDoes()
            left -= step
        }
    }

    private fun refocusAsTheTvDoes() {
        val content = compose.activity.findViewById<android.view.ViewGroup>(android.R.id.content) ?: return
        val owner = generateSequence(listOf<View>(content)) { level -> level.flatMap { (it as? android.view.ViewGroup)?.let { group -> (0 until group.childCount).map(group::getChildAt) }.orEmpty() }.takeIf { it.isNotEmpty() } }
            .flatten().firstOrNull { it.javaClass.name.endsWith("AndroidComposeView") } ?: return
        if (!owner.hasFocus() && owner.isAttachedToWindow) owner.requestFocus(View.FOCUS_DOWN)
    }

    private fun network() {
        Thread.sleep(12)
        shadowOf(Looper.getMainLooper()).idle()
    }

    private fun leave() {
        val graph = shown.value
        shown.value = null
        DebugSignIn.pendingTitle.value = null
        runCatching { settle(500) }
        graph?.let {
            runCatching { it.music.stop() }
            it.appScope.cancel()
        }
    }

    private companion object {
        /** A step in brightness between neighbouring pixels that only an edge drawn on the backdrop (a letter's) makes. */
        const val SHARP_EDGE = 48

        /** The menus' panels (each over the page: what it covers is not an overlap of words). */
        val MENU_TAGS = setOf("menu-panel", "filter-menu", "account-menu")

        /** The least gap between a row's title and what trails it (a menu's hint or ✓ stands this far off its label). */
        const val MIN_TRAILING_GAP_DP = 6f

        /** The stage's clock in these drawings: 2026-11-24 20:00 UTC. */
        const val STAGE_CLOCK_MS = 1_795_550_400_000L
    }
}
