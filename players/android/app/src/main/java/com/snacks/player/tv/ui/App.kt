package com.snacks.player.tv.ui

import android.util.Log
import com.snacks.player.tv.BuildConfig
import kotlinx.coroutines.flow.filterNotNull
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.background
import androidx.compose.ui.draw.drawBehind
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.setValue
import androidx.compose.animation.togetherWith
import androidx.compose.runtime.key
import kotlinx.coroutines.launch
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.focus.focusProperties
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveableStateHolder
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.focus.focusRequester
import androidx.compose.foundation.focusGroup
import androidx.lifecycle.viewmodel.compose.LocalViewModelStoreOwner
import androidx.compose.ui.input.key.Key
import androidx.compose.ui.input.key.KeyEventType
import androidx.compose.ui.input.key.key
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.input.key.type
import com.snacks.player.tv.AppGraph
import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.auth.DebugSignIn
import com.snacks.player.tv.data.Catalog
import com.snacks.player.tv.data.SearchModel
import com.snacks.player.tv.playback.MusicRules
import com.snacks.player.tv.ui.detail.DetailScreen
import com.snacks.player.tv.ui.home.HomeScreen
import com.snacks.player.tv.ui.music.NowPlayingScreen
import com.snacks.player.tv.ui.person.PersonScreen
import com.snacks.player.tv.ui.player.PlayerScreen
import com.snacks.player.tv.ui.search.SearchScreen
import com.snacks.player.tv.ui.settings.SettingsScreen
import com.snacks.player.tv.ui.start.ConnectScreen
import com.snacks.player.tv.ui.start.ProfilesScreen
import com.snacks.player.tv.ui.start.SignInScreen

/** Connect → sign in → profile → browse. The first three are gates on the auth state; browsing has a back stack. */
@Composable
fun SnacksTvApp(graph: AppGraph) {
    // A Back that nothing on screen takes goes nowhere: only Home's confirmed exit leaves the app (registered first, so
    // every screen's own Back comes before it).
    BackHandler { }
    val auth by graph.auth.state.collectAsState()
    LaunchedEffect(auth.signedIn) {
        if (auth.signedIn) runCatching { graph.auth.resume() }
    }
    // Music playing keeps the TV's screen on, as a film does (the TV sleeps after its timeout without a press, 15 min on
    // the owner's); stopped or paused, the TV's timeout again, 10 s on (a track's start is no stop: it buffers a moment).
    val music by graph.music.state.collectAsState()
    val root = androidx.compose.ui.platform.LocalView.current
    LaunchedEffect(music.playing) {
        if (music.playing) root.keepScreenOn = true
        else {
            kotlinx.coroutines.delay(MUSIC_SCREEN_GRACE_MS)
            root.keepScreenOn = false
        }
    }
    val settings by graph.settings.collectAsState()
    // Settings › Interface › Navigation sounds: the cursor's tick follows it at once.
    LaunchedEffect(settings.navigationSounds) { NavSound.enabled = settings.navigationSounds }
    SnacksTheme {
      // No overscroll glow on a TV (it drew on every list in Home's first frame).
      @OptIn(androidx.compose.foundation.ExperimentalFoundationApi::class)
      // Settings › Text size: every word but the subtitles at its scale (TextScaled).
      CompositionLocalProvider(
          com.snacks.player.tv.ui.music.LocalMusic provides graph.music,
          LocalReduceMotion provides settings.reduceMotion, androidx.compose.foundation.LocalOverscrollConfiguration provides null,
          LocalTextScale provides com.snacks.player.tv.data.SettingsOptions.textScale(settings.textSize),
      ) { TextScaled {
        // The app's canvas under every screen (drawn as a fill; timing builds with `nounderlay` skip it while Home's stage
        // covers the whole screen, StageCover).
        Box(Modifier.fillMaxSize().drawBehind { if (!StageCover.covers) drawRect(Palette.Canvas) }) {
            val active = auth.active
            // Debug builds name the root screen in the log (the on-TV check reads it before it presses Back).
            val root = when {
                auth.serverUrl == null -> "Connect"
                !auth.signedIn || auth.addingAccount -> "SignIn"
                active == null -> "Profiles"
                else -> null
            }
            if (BuildConfig.DEBUG && root != null) {
                val context = androidx.compose.ui.platform.LocalContext.current
                LaunchedEffect(root) { markTop(context, "root $root") }
            }
            // A screen change (the picker, a profile coming in): keys that began before it stop there.
            androidx.compose.runtime.remember(root ?: "profile ${active?.id}") { ScreenChanges.count++ }
            when {
                auth.serverUrl == null -> ScopedViewModels("connect") { BackAsksExit { ConnectScreen(graph) } }
                !auth.signedIn || auth.addingAccount -> ScopedViewModels("sign-in") { SignInScreen(graph) }
                active == null -> ScopedViewModels("profiles") { BackAsksExit { ProfilesScreen(graph) } }
                else -> key(active.id) {
                    Browse(graph)
                    com.snacks.player.tv.ui.music.QueueNotice(graph.music, Modifier.align(androidx.compose.ui.Alignment.BottomCenter))
                }
            }
            // The screen changed to is composed (with its Back handlers): a Back waiting for it goes now (MainActivity).
            androidx.compose.runtime.SideEffect { ScreenChanges.shown = ScreenChanges.count }
        }
      } }
    }
}

/** What Play starts for a title: a movie or episode itself, a show's next episode (resume unless [fromStart]). */
private suspend fun playRequestFor(graph: AppGraph, item: Item, fromStart: Boolean): PlayRequest? {
    val start = if (fromStart) 0.0 else null
    return when (item.type) {
        "movie", "episode" -> PlayRequest(
            item.id,
            if (item.type == "episode") item.grandparent?.title ?: item.title else item.title,
            if (item.type == "episode") listOfNotNull(Catalog.episodeCode(item.parentIndex, item.index), item.title).joinToString(" · ") else null,
            start,
        )
        "show" -> graph.media.item(item.id).nextEpisode?.let { next ->
            PlayRequest(next.id, item.title, listOfNotNull(Catalog.episodeCode(next.parentIndex, next.index), next.title).joinToString(" · "), start)
        }
        else -> null
    }
}

@Composable
private fun Browse(graph: AppGraph) {
    val profileId = graph.auth.state.value.active?.id
    val navigator = remember {
        Navigator(Screen.Home).also { navigator ->
            // Back from the profile picker to the profile that was watching (Cancel): the screens it was on come back, so
            // the picker returns to the screen that opened it (Settings), not to Home.
            graph.leftScreens.take(profileId)?.forEach { navigator.push(it) }
            // Left from an account menu: focus goes back to the avatar it hangs from, on the screen it was opened from.
            if (graph.leftScreens.backToAvatar()) navigator.top.opener.let { it.opening(AVATAR_KEY); it.arm() }
        }
    }
    val saved = rememberSaveableStateHolder()
    val scope = androidx.compose.runtime.rememberCoroutineScope()
    DisposableEffect(navigator) {
        navigator.onRemoved { saved.removeState(it.id) }
        // A screen leaving the stack keeps its view models until it has faded out (it is still drawn meanwhile).
        navigator.deferDispose = { release -> scope.launch(com.snacks.player.tv.LaunchFailures.handler) { kotlinx.coroutines.delay(SCREEN_FADE_OUT_MS + 200L); release() } }
        onDispose {
            navigator.deferDispose = null
            // Left for the profile picker (Switch profile): the screens are kept for a Cancel (never a playback).
            val auth = graph.auth.state.value
            if (profileId != null && auth.active == null && auth.previous?.id == profileId) {
                graph.leftScreens.keep(profileId, navigator.stack.drop(1).map { it.screen }.filter { it !is Screen.Player })
            }
            navigator.disposeAll()
        }
    }
    if (BuildConfig.DEBUG) {
        DisposableEffect(navigator) {
            NavigatorProbe.current = navigator
            onDispose { if (NavigatorProbe.current === navigator) NavigatorProbe.current = null }
        }
    }
    BackHandler(enabled = navigator.canPop) { navigator.pop() }
    // A Back pressed while the profile picker's Cancel was waiting (HeldBack): this screen's, once it is composed with its
    // Back handlers in place.
    val backs = androidx.activity.compose.LocalOnBackPressedDispatcherOwner.current?.onBackPressedDispatcher
    LaunchedEffect(navigator) {
        if (!HeldBack.pending) return@LaunchedEffect
        HeldBack.pending = false
        androidx.compose.runtime.withFrameNanos { }
        backs?.onBackPressed()
    }
    // A push or pop composed: its screen's Back handlers are in place (and the leaving screen's off).
    val composedTop = navigator.top
    androidx.compose.runtime.SideEffect { if (navigator.top === composedTop) ScreenChanges.shown = ScreenChanges.count }

    // Debug builds: a launch that names a title or a screen opens it (and plays it when asked) once Home is up. The flow is
    // collected, not used as an effect key: clearing the request must not cancel its own lookup.
    LaunchedEffect(navigator) {
        DebugSignIn.pendingTitle.filterNotNull().collect { request ->
            DebugSignIn.pendingTitle.value = null
            openDebugRequest(graph, navigator, request)
        }
    }

    val entry = navigator.top
    if (BuildConfig.DEBUG) {
        val context = androidx.compose.ui.platform.LocalContext.current
        LaunchedEffect(entry.id) { markTop(context, (if (navigator.canPop) "pushed " else "root ") + entry.screen::class.simpleName) }
    }
    // After a Back: keys wait for focus to land on the screen shown again, frame by frame (ArrivingScreen).
    LaunchedEffect(entry.id) {
        while (ArrivingScreen.waiting) {
            androidx.compose.runtime.withFrameNanos { }
            ArrivingScreen.frame(entry.id)
        }
    }
    // A video starting stops the music; with no video on top, the remote's media keys drive the album playing.
    val music by graph.music.state.collectAsState()
    LaunchedEffect(entry.screen) {
        if (entry.screen is Screen.Player) graph.music.stop()
    }
    Box(
        Modifier.fillMaxSize().onPreviewKeyEvent { event ->
            if (!music.active || entry.screen is Screen.Player || event.type != KeyEventType.KeyDown) return@onPreviewKeyEvent false
            when (event.key) {
                Key.MediaPlayPause, Key.MediaPlay, Key.MediaPause -> { graph.music.toggle(); true }
                Key.MediaNext, Key.MediaFastForward -> { graph.music.next(); true }
                Key.MediaPrevious, Key.MediaRewind -> { graph.music.previous(); true }
                else -> false
            }
        },
    ) {
    // Screen to screen: the new screen fades in over the old one as it fades out (layer alpha, no relayout). The player's
    // video surface cannot fade, so screens to and from the player switch at once (its start-up screen takes over).
    val screenOf: @Composable (Entry) -> Unit = { shown ->
        // A screen whose view models were released (it left the stack) composes nothing more, whatever frame of it comes:
        // never a view model again in its released store (a player and its playback session that nothing would end).
        if (!shown.released) when (val screen = shown.screen) {
            Screen.Home -> HomeScreen(graph, navigator)
            is Screen.Detail -> DetailScreen(graph, navigator, screen.itemId, screen.landOn)
            is Screen.Player -> PlayerScreen(graph, navigator, shown, screen.play)
            Screen.Search -> SearchScreen(graph, navigator)
            Screen.Settings -> SettingsScreen(graph, navigator)
            Screen.NowPlaying -> NowPlayingScreen(graph, navigator)
            is Screen.Person -> PersonScreen(graph, navigator, screen.personId)
        }
    }
    // (Timing builds, `keepback`:) the screen under the top one stays composed, so Back shows it without building it again.
    if (com.snacks.player.tv.PerfSwitches.keepBack) {
        KeptScreens(navigator, saved, screenOf)
        return@Box
    }
    androidx.compose.animation.AnimatedContent(
        targetState = entry,
        contentKey = { it.id },
        transitionSpec = {
            if (initialState.screen is Screen.Player || targetState.screen is Screen.Player) {
                (androidx.compose.animation.EnterTransition.None togetherWith androidx.compose.animation.ExitTransition.None).using(null)
            } else {
                (
                    androidx.compose.animation.fadeIn(androidx.compose.animation.core.tween(SCREEN_FADE_IN_MS, easing = EaseOut)) togetherWith
                        androidx.compose.animation.fadeOut(androidx.compose.animation.core.tween(SCREEN_FADE_OUT_MS, easing = EaseOut))
                ).using(null)
            }
        },
        label = "screen",
    ) { shown ->
        // Whether this screen has finished coming in (no screen-to-screen fade running), for what it may skip drawing then.
        @OptIn(androidx.compose.animation.ExperimentalAnimationApi::class)
        val settled = remember(transition) {
            androidx.compose.runtime.derivedStateOf {
                transition.currentState == androidx.compose.animation.EnterExitState.Visible && transition.targetState == androidx.compose.animation.EnterExitState.Visible
            }
        }
        saved.SaveableStateProvider(shown.id) {
            CompositionLocalProvider(LocalViewModelStoreOwner provides shown, LocalScreenSettled provides settled, LocalOpener provides shown.opener) {
                // Each screen keeps the elements that had focus on it (KeptFocus): when focus leaves the screen altogether
                // (the element it was on went with a change of content: a tab's page replaced, a row reloaded, a button gone),
                // it goes back to the latest of them still there instead of falling to the top of the screen. Not the
                // player's, whose controls hide with focus on purpose.
                val kept = remember { KeptFocus() }
                val keeper = androidx.compose.runtime.rememberCoroutineScope()
                val hadFocus = remember { booleanArrayOf(false) }
                // Decided once per screen: the focus group and the ledger never come or go while it is on screen.
                val keeps = remember { shown.screen !is Screen.Player && FocusKeeper.on && !com.snacks.player.tv.PerfSwitches.noKeeper }
                // The screen on top, for keys pressed after a Back to wait for its focus (ArrivingScreen).
                androidx.compose.runtime.SideEffect { if (navigator.top.id == shown.id) ArrivingScreen.onTop(shown.id, kept) }
                CompositionLocalProvider(LocalKeptFocus provides kept.takeIf { keeps }) {
                    // A screen being left (another one is on top now, it is fading out) takes no keys: a second Select on the
                    // card that opened the next screen does nothing, and a move pressed before the next screen has focus does
                    // not wander through the old one (whose focus goes with it).
                    @OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
                    Box(
                        Modifier
                            // A key reaching the screen that is leaving goes nowhere, and it is not the viewer's move on the screen
                            // coming: a restore there keeps its target (KeyActivity counts only keys a screen took).
                            .onPreviewKeyEvent { event ->
                                val leaving = navigator.top.id != shown.id
                                if (leaving && event.type == androidx.compose.ui.input.key.KeyEventType.KeyDown) KeyActivity.count--
                                leaving
                            }
                            // Focus coming back into the screen from nowhere (the TV asks for it again as soon as it is lost, and it
                            // would land top left: the bar's Home) goes to the latest element that had it.
                            .then(if (keeps) Modifier.focusProperties { enter = { direction -> kept.entry(direction) } }.focusGroup() else Modifier)
                            .onFocusChanged { state ->
                                val lost = hadFocus[0] && !state.hasFocus
                                hadFocus[0] = state.hasFocus
                                kept.inside = state.hasFocus
                                if (lost && keeps && navigator.top.id == shown.id) {
                                    keeper.launch(com.snacks.player.tv.LaunchFailures.handler) {
                                        // A move within the screen loses focus for no frame; only a real loss is put right.
                                        androidx.compose.runtime.withFrameNanos { }
                                        androidx.compose.runtime.withFrameNanos { }
                                        if (!hadFocus[0] && navigator.top.id == shown.id) kept.restore()
                                    }
                                }
                            },
                        propagateMinConstraints = true,
                    ) {
                        screenOf(shown)
                    }
                }
            }
        }
    }
    }
}

/** How many times this screen has come back on top (`keepback`): what a screen does each time it shows again keys on it. */
val LocalShowCount = androidx.compose.runtime.staticCompositionLocalOf<androidx.compose.runtime.State<Int>> { androidx.compose.runtime.mutableIntStateOf(0) }

/** One back-stack entry as [KeptScreens] composes it: its fade, how often it came back, its focus, whether it settled. */
private class KeptEntry(val entry: Entry, initialAlpha: Float) {
    val alpha = androidx.compose.animation.core.Animatable(initialAlpha)
    val shows = androidx.compose.runtime.mutableIntStateOf(0)
    val focus = androidx.compose.ui.focus.FocusRequester()
    val settled = androidx.compose.runtime.mutableStateOf(initialAlpha == 1f)
    val kept = KeptFocus()
}

/**
 * (Timing builds, `keepback`:) the screens as [Browse]'s AnimatedContent shows them (the new one fading in over 260 ms
 * over the old fading out over 200 ms; to and from the player at once), but the screen under the top one stays composed
 * (laid out, unseen, unplaced), so Back shows it without building it again; focus goes back to the element it had
 * ([KeptFocus]). A screen two below is composed again once the screen has been still for a moment.
 */
@OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
@Composable
internal fun KeptScreens(navigator: Navigator, saved: androidx.compose.runtime.saveable.SaveableStateHolder, screenOf: @Composable (Entry) -> Unit) {
    val stack = navigator.stack
    val top = stack.last()
    val below = stack.getOrNull(stack.size - 2)?.takeIf { it.screen !is Screen.Player }
    val kept = remember { HashMap<Long, KeptEntry>() }
    // The ids composed last frame: a screen already composed stays composed while it is the top or the one below it.
    val alive = remember { HashSet<Long>() }
    var shownTop by remember { androidx.compose.runtime.mutableStateOf(top) }
    var exiting by remember { androidx.compose.runtime.mutableStateOf(emptyList<Entry>()) }
    var composeBelow by remember { androidx.compose.runtime.mutableStateOf(true) }
    fun keptOf(entry: Entry): KeptEntry = kept.getOrPut(entry.id) { KeptEntry(entry, if (kept.isEmpty()) 1f else 0f) }
    // A screen just popped: still composed and drawn (fading out under the one shown again) from the very frame the stack
    // changed, until its fade has ended.
    val leavingTop = shownTop.takeIf { it !== top && it !in stack }
    LaunchedEffect(top) {
        val old = shownTop
        if (old === top) return@LaunchedEffect
        val popped = old !in stack
        val entering = keptOf(top)
        val leaving = keptOf(old)
        if (popped) exiting = exiting + old
        shownTop = top
        entering.settled.value = false
        leaving.settled.value = false
        composeBelow = false
        if (popped) entering.shows.intValue++
        try {
            kotlinx.coroutines.coroutineScope {
                if (old.screen is Screen.Player || top.screen is Screen.Player) {
                    entering.alpha.snapTo(1f)
                    leaving.alpha.snapTo(0f)
                } else {
                    launch { entering.alpha.animateTo(1f, androidx.compose.animation.core.tween(SCREEN_FADE_IN_MS, easing = EaseOut)) }
                    launch { leaving.alpha.animateTo(0f, androidx.compose.animation.core.tween(SCREEN_FADE_OUT_MS, easing = EaseOut)) }
                }
                // A screen shown again gets back the element it had focused ([KeptFocus]).
                if (popped) launch {
                    androidx.compose.runtime.withFrameNanos { }
                    // The very element it had focused; else the screen's first (its top left).
                    if (!entering.kept.restore()) entering.focus.requestFocusIfAttached()
                    // The card that opened the page above is the one restored: nothing more to give it later.
                    entering.entry.opener.done()
                }
            }
        } finally {
            // Also when another move cuts the fade short: the screen that left is unseen, the one on top settled.
            kotlinx.coroutines.withContext(kotlinx.coroutines.NonCancellable) {
                if (navigator.top !== old) leaving.alpha.snapTo(0f)
                if (navigator.top === top) {
                    entering.alpha.snapTo(1f)
                    entering.settled.value = true
                }
                if (popped) {
                    exiting = exiting - old
                    kept.remove(old.id)
                }
            }
        }
        // The screen under the new top, if it is not composed: once the screen has been still for a moment.
        var keys = KeyActivity.count
        while (true) {
            kotlinx.coroutines.delay(KEEP_BELOW_STILL_MS)
            if (KeyActivity.count == keys) break
            keys = KeyActivity.count
        }
        composeBelow = true
    }
    val composed = buildList {
        if (below != null && (below.id in alive || composeBelow)) add(below)
        addAll(exiting.filter { it !== top && it !== below })
        if (leavingTop != null && leavingTop !in exiting) add(leavingTop)
        add(top)
    }
    androidx.compose.runtime.SideEffect {
        alive.clear()
        composed.forEach { alive += it.id }
        kept.keys.retainAll(stack.map { it.id }.toSet() + exiting.map { it.id }.toSet() + shownTop.id)
    }
    androidx.compose.ui.layout.Layout(
        content = {
            composed.forEach { shown ->
                androidx.compose.runtime.key(shown.id) {
                    val k = keptOf(shown)
                    // (The screen on top, for keys pressed after a Back to wait for its focus: ArrivingScreen.)
                    androidx.compose.runtime.SideEffect { if (navigator.top.id == shown.id) ArrivingScreen.onTop(shown.id, k.kept) }
                    Box(
                        Modifier.fillMaxSize()
                            .graphicsLayer { alpha = k.alpha.value }
                            .focusHandle(k.focus)
                            .focusGroup()
                            .onFocusChanged { k.kept.inside = it.hasFocus },
                    ) {
                        saved.SaveableStateProvider(shown.id) {
                            CompositionLocalProvider(
                                LocalViewModelStoreOwner provides shown, LocalScreenSettled provides k.settled,
                                LocalOpener provides shown.opener, LocalShowCount provides k.shows, LocalKeptFocus provides k.kept,
                            ) { screenOf(shown) }
                        }
                    }
                }
            }
        },
        modifier = Modifier.fillMaxSize(),
    ) { measurables, constraints ->
        // Every composed screen is measured (its lists keep their items), only the ones on screen are placed.
        val placeables = measurables.map { it.measure(constraints) }
        layout(constraints.maxWidth, constraints.maxHeight) {
            placeables.forEachIndexed { i, placeable ->
                val shown = composed.getOrNull(i) ?: return@forEachIndexed
                val k = kept[shown.id]
                if (shown === top || shown === leavingTop || shown in exiting || (k != null && k.alpha.value > 0f)) placeable.place(0, 0)
            }
        }
    }
}

/** How long the screen must be still before the screen two below the top is composed again (`keepback`). */
private const val KEEP_BELOW_STILL_MS = 1_000L

/** Screen to screen: the new one fades in over 260 ms while the old one fades out over 200 ms. */
private const val SCREEN_FADE_IN_MS = 260
private const val SCREEN_FADE_OUT_MS = 200

/** What a debug launch asked for (DebugSignIn.TitleRequest), opened over Home. */
private suspend fun openDebugRequest(graph: AppGraph, navigator: Navigator, request: DebugSignIn.TitleRequest) {
    while (navigator.canPop) navigator.pop()
    when (request.screen) {
        "search" -> {
            DebugSignIn.pendingQuery.value = request.query
            navigator.push(Screen.Search)
            return
        }
        "settings" -> {
            navigator.push(Screen.Settings)
            return
        }
        "profiles" -> {
            graph.auth.leaveProfile()
            return
        }
    }
    val item = try {
        request.item?.let { graph.media.item(it) }
            ?: request.title?.let { title ->
                DebugSignIn.matchTitle(title, graph.media.search(title, SearchModel.TYPES.joinToString(","), 20).groups.flatMap { it.items })
            }
            ?: if (request.screen == "album") graph.media.items("album", "title", 0, 1).items.firstOrNull() else null
    } catch (error: ApiException) {
        Log.w(SCREEN_TAG, "debug title: ${error.code} (${error.status})")
        null
    }
    if (item == null) {
        Log.w(SCREEN_TAG, "debug title: nothing matched")
        return
    }
    navigator.push(Screen.Detail(item.id))
    if (!request.play) return
    if (item.type == "album") {
        val album = try { graph.media.item(item.id) } catch (error: ApiException) { return }
        val (queue, start) = MusicRules.queue(album.tracks, null)
        if (queue.isNotEmpty()) {
            graph.music.play(album, queue, start)
            navigator.push(Screen.NowPlaying)
        }
    } else {
        val play = try { playRequestFor(graph, item, request.fromStart) } catch (error: ApiException) { null }
        play?.let { navigator.push(Screen.Player(it)) }
    }
}

/** Debug-only log tag naming the screen on top ("root Home", "pushed Search", "root Profiles"). */
private const val SCREEN_TAG = "SnacksScreen"

/**
 * Debug builds: the screen on top, logged and kept in the app's private files (`files/top-screen.txt`), which the on-TV
 * check reads (`run-as … cat`, read-only) before it presses Back: the TV's busy log buffer can rotate the line away.
 */
private fun markTop(context: android.content.Context, text: String) {
    if (!BuildConfig.DEBUG) return
    Log.i(SCREEN_TAG, text)
    runCatching { java.io.File(context.filesDir, "top-screen.txt").writeText(text) }
}

/** How long the screen stays on after the music stops (SnacksTvApp). */
internal const val MUSIC_SCREEN_GRACE_MS = 10_000L

/** Whether the screen on top has finished coming in (no screen-to-screen fade running). */
val LocalScreenSettled = androidx.compose.runtime.staticCompositionLocalOf<androidx.compose.runtime.State<Boolean>> { androidx.compose.runtime.mutableStateOf(true) }

/**
 * (Timing builds, `nounderlay`:) Home's stage covers the whole screen with opaque paint right now (its picture, or its
 * colour field), with no screen-to-screen fade running: the app's canvas under it need not be drawn.
 */
object StageCover {
    var covers by androidx.compose.runtime.mutableStateOf(false)
}
