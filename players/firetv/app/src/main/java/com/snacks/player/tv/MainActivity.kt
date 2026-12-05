package com.snacks.player.tv

import android.content.Intent
import android.os.Bundle
import android.view.KeyEvent
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import com.snacks.player.tv.auth.DebugSignIn
import com.snacks.player.tv.playback.PlaybackFlags
import com.snacks.player.tv.ui.SnacksTvApp

class MainActivity : ComponentActivity() {

    override fun onCreate(savedInstanceState: Bundle?) {
        if (BuildConfig.DEBUG) android.util.Log.i("SnacksScreen", "activity created (restored: ${savedInstanceState != null})")
        super.onCreate(savedInstanceState)
        FrameLog.attach(this)
        DrawnFrames.attach(this)
        readFlags(intent)
        // (Timing builds' `rnlayer`: before the first Compose layer is made.)
        RenderNodeLayers.unlock()
        val graph = (application as SnacksApp).graph
        com.snacks.player.tv.ui.HeldKeys.attach(heldKeysGo, nextFrame = { step -> window.decorView.postOnAnimation(step) })
        setContent { SnacksTvApp(graph) }
        RenderNodeLayers.logLayers(this)
    }

    /**
     * Keys a screen held back (HeldKeys) go on from here once let through, as the remote's keys come in: to a menu window
     * in front (one a kept Select opened), else through the activity.
     */
    private val heldKeysGo: (KeyEvent) -> Unit = { event ->
        val menu = com.snacks.player.tv.ui.MenuWindows.front
        if (menu != null) menu.rootView.dispatchKeyEvent(event) else dispatchKeyEvent(event)
    }

    /**
     * Back always means "go back": Compose would otherwise spend the first press moving focus out of the focused item
     * (FocusDirection.Exit), so leaving a screen took two presses. Routed to the OnBackPressedDispatcher (BackHandler),
     * never to the deprecated onBackPressed. A shown keyboard still takes Back first (it sees keys before the app).
     */
    override fun onResume() {
        super.onResume()
        LeaveApp.gate.onResume(android.os.SystemClock.uptimeMillis())
        keepAwakeForTests()
    }

    /** The app going away (Home, the screensaver, standby): a press begun before it acts on nothing ([PressEpoch]). */
    override fun onPause() {
        PressEpoch.away()
        super.onPause()
    }

    /** Stopped (Home, standby): a Back held for the profile coming back (HeldBack) goes nowhere, as any Back now would. */
    override fun onStop() {
        com.snacks.player.tv.ui.HeldBack.pending = false
        super.onStop()
    }

    /** The window losing focus (a system overlay, a menu's own window opening): as for [onPause]. */
    override fun onWindowFocusChanged(hasFocus: Boolean) {
        if (!hasFocus) PressEpoch.away()
        super.onWindowFocusChanged(hasFocus)
    }

    /**
     * Test builds (debug and bench) in a test run (the `mute` / debug extras seen): the screen stays on while the app is in front, so an
     * on-TV check is not interrupted by the TV's sleep or screensaver. Release builds keep it on only during video (the
     * player view's keepScreenOn).
     */
    private fun keepAwakeForTests() {
        if (TestBuild.current && LeaveApp.testRunSeen) window.addFlags(android.view.WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
    }

    /** Keys that went down before the screen changed: their repeats and release go nowhere. */
    private val acrossScreens = KeysAcrossScreens()

    /**
     * Back goes to the screen on top. Right after a push or pop (Back pressed at once after Select) that screen is not
     * composed yet and the leaving one still holds its Back handlers: Back waits for it (a few frames at most).
     */
    internal fun backOnceShown(tries: Int) {
        // Come due once the app has gone away (Home or standby right after the Back): it does nothing. The screens' Back
        // handlers stand down while the app is away, and the activity's own Back would close the app.
        if (!lifecycle.currentState.isAtLeast(androidx.lifecycle.Lifecycle.State.STARTED)) return
        if (com.snacks.player.tv.ui.ScreenChanges.pending && tries < BACK_WAIT_FRAMES) {
            window.decorView.postOnAnimation { backOnceShown(tries + 1) }
            return
        }
        onBackPressedDispatcher.onBackPressed()
    }

    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        FrameLog.key(event)
        // (Timing builds' `keyprof`: a sampled method trace from Home's first D-pad key.)
        KeyProf.key(this, event)
        // Held back for a moment (Home while focus follows a card a reload moved): kept, and acted on once let through.
        if (com.snacks.player.tv.ui.HeldKeys.take(event)) return true
        if ((event.action == KeyEvent.ACTION_DOWN || event.action == KeyEvent.ACTION_UP) &&
            !acrossScreens.passes(event.action == KeyEvent.ACTION_DOWN, event.keyCode, event.repeatCount, com.snacks.player.tv.ui.ScreenChanges.count)
        ) return true
        if (event.action == KeyEvent.ACTION_DOWN) com.snacks.player.tv.ui.KeyActivity.count++
        // A direction's press arms the cursor's tick, played by the element it moves focus to (NavSound).
        com.snacks.player.tv.ui.NavSound.key(window.decorView, event)
        if (event.keyCode == KeyEvent.KEYCODE_DPAD_CENTER || event.keyCode == KeyEvent.KEYCODE_ENTER || event.keyCode == KeyEvent.KEYCODE_NUMPAD_ENTER) {
            LeaveApp.gate.onSelectKey(event.action == KeyEvent.ACTION_DOWN, event.repeatCount, event.downTime, event.eventTime)
            // A held Select acts once: its repeats go no further than the first (a card's long press, where it has one).
            if (!SelectRepeats.passes(event.action == KeyEvent.ACTION_DOWN, event.repeatCount)) return true
        }
        if (event.keyCode == KeyEvent.KEYCODE_BACK) {
            if (event.action == KeyEvent.ACTION_UP && !event.isCanceled) backOnceShown(0)
            return true
        }
        if (super.dispatchKeyEvent(event)) return true
        // (Timing builds' `edgekeys`:) a direction's press with no card that way, taken: see EdgeKeys.
        if (EdgeKeys.taken(this, event)) return true
        // A direction's release nothing took (focus moves on the press): taken here, so the window does not run its
        // handling of an unhandled key (listeners, fallback) on every release. Nothing acts on these releases.
        // (Timing builds: `nokeyup` turns it off.)
        return PerfSwitches.keyUp && event.action == KeyEvent.ACTION_UP && (
            event.keyCode == KeyEvent.KEYCODE_DPAD_UP || event.keyCode == KeyEvent.KEYCODE_DPAD_DOWN ||
                event.keyCode == KeyEvent.KEYCODE_DPAD_LEFT || event.keyCode == KeyEvent.KEYCODE_DPAD_RIGHT
            )
    }

    /** Home (or another app) took the screen: the album pauses; the viewer resumes it from Now Playing or the media keys. */
    override fun onDestroy() {
        if (BuildConfig.DEBUG) android.util.Log.i("SnacksScreen", "activity destroyed (changing configurations: $isChangingConfigurations)")
        DrawnFrames.detach(this)
        com.snacks.player.tv.ui.HeldKeys.detach(heldKeysGo)
        super.onDestroy()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        // (Timing builds:) a request for the memory line only, sent to the running app after a walk; nothing else changes.
        if (intent.getBooleanExtra(HeroLog.EXTRA_MEMORY, false)) {
            HeroLog.memory(this, "on-request", force = true)
            return
        }
        setIntent(intent)
        readFlags(intent)
    }

    private fun readFlags(intent: Intent?) {
        val present = intent?.hasExtra(PlaybackFlags.EXTRA_MUTE) == true
        // Test builds (debug and bench: TestBuild) honour `mute`; release ignores it.
        PlaybackFlags.apply(TestBuild.current, present, present && intent!!.getBooleanExtra(PlaybackFlags.EXTRA_MUTE, false))
        // A test run (the extra seen at all, true or false) may never leave the app: see LeaveApp.
        LeaveApp.noteLaunch(TestBuild.current, present)
        keepAwakeForTests()
        PerfSwitches.apply(BuildConfig.PERF, intent?.getStringExtra(PerfSwitches.EXTRA))
        DrawnFrames.settle()
        // Debug builds, and benchmark builds for timing on the TV (BuildConfig.PERF), take the debug launch extras.
        val testBuild = TestBuild.current
        if (testBuild && intent != null) {
            val launch = DebugSignIn.Launch(
                server = intent.getStringExtra(DebugSignIn.EXTRA_SERVER),
                user = intent.getStringExtra(DebugSignIn.EXTRA_USER),
                login = intent.getBooleanExtra(DebugSignIn.EXTRA, false),
                profile = intent.getStringExtra(DebugSignIn.EXTRA_PROFILE),
                title = intent.getStringExtra(DebugSignIn.EXTRA_TITLE),
                item = intent.getIntExtra(DebugSignIn.EXTRA_ITEM, 0).takeIf { it > 0 },
                play = intent.getBooleanExtra(DebugSignIn.EXTRA_PLAY, false),
                fromStart = intent.getBooleanExtra(DebugSignIn.EXTRA_FROM_START, false),
                screen = intent.getStringExtra(DebugSignIn.EXTRA_SCREEN),
                query = intent.getStringExtra(DebugSignIn.EXTRA_QUERY),
            )
            val asked = launch.login || launch.server != null || launch.profile != null || launch.title != null || launch.item != null ||
                launch.screen != null
            // Any debug launch extra is a test run too.
            LeaveApp.noteLaunch(testBuild, asked)
            if (asked) {
                val graph = (application as SnacksApp).graph
                DebugSignIn.run(testBuild, launch, filesDir, graph.auth, graph.appScope)
            }
        }
    }

    private companion object {
        /** How many frames Back waits at most for a screen change to be composed. */
        const val BACK_WAIT_FRAMES = 6
    }
}
