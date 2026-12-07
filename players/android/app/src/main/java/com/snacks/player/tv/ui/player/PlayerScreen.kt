package com.snacks.player.tv.ui.player

import com.snacks.player.tv.ui.CutText
import com.snacks.player.tv.ui.pressGuard
import com.snacks.player.tv.ui.focusHandle
import com.snacks.player.tv.ui.requestFocusIfAttached
import androidx.compose.foundation.layout.widthIn
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.zIndex
import kotlinx.coroutines.launch
import androidx.compose.ui.unit.em
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.asImageBitmap
import com.snacks.player.tv.ui.debugFocus
import android.app.Application
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.annotation.OptIn
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.core.animateFloat
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.platform.testTag
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.focusable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.wrapContentSize
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.focus.focusProperties
import com.snacks.player.tv.ui.orDefault
import androidx.compose.foundation.focusGroup
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.key.Key
import androidx.compose.ui.input.key.KeyEventType
import androidx.compose.ui.input.key.key
import androidx.compose.ui.input.key.onKeyEvent
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.input.key.type
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.viewmodel.compose.viewModel
import androidx.media3.common.util.UnstableApi
import androidx.media3.ui.AspectRatioFrameLayout
import androidx.media3.ui.PlayerView
import androidx.tv.material3.MaterialTheme
import androidx.tv.material3.Text
import coil.compose.AsyncImage
import com.snacks.player.tv.AppGraph
import com.snacks.player.tv.api.ServerAddress
import com.snacks.player.tv.api.TrickplayManifest
import com.snacks.player.tv.data.Artwork
import com.snacks.player.tv.data.Catalog
import com.snacks.player.tv.playback.EndOfTitle
import com.snacks.player.tv.playback.MenuOption
import com.snacks.player.tv.playback.Trickplay
import com.snacks.player.tv.ui.Entry
import com.snacks.player.tv.ui.FocusSurface
import com.snacks.player.tv.ui.Navigator
import com.snacks.player.tv.ui.Palette
import com.snacks.player.tv.ui.PauseGlyph
import com.snacks.player.tv.ui.PillButton
import com.snacks.player.tv.ui.PlayGlyph
import com.snacks.player.tv.ui.PlayRequest
import com.snacks.player.tv.ui.Screen
import com.snacks.player.tv.ui.Spinner
import com.snacks.player.tv.ui.initialFocus
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import java.util.Locale
import com.snacks.player.tv.ui.withText

internal enum class Panel { None, Audio, Subtitles, Quality, Speed }

private const val SEEK_STEP_MS = 10_000L
private const val FAST_FORWARD_MS = 30_000L
private const val HIDE_AFTER_MS = 5_000L
private const val PREVIEW_COMMIT_MS = 900L

/** The keys that scrub: a held one's release plays from its preview. */
private val SCRUB_KEYS = setOf(Key.DirectionLeft, Key.DirectionRight, Key.MediaFastForward, Key.MediaRewind)

/** The menus are built ahead this long after the controls appear (their own fade-in done first). */
private const val MENUS_AHEAD_AFTER_MS = 300L

/** The timeline fading under an open menu and back (Home's stage words under its quick menu fade the same). */
private const val MENU_UNDER_FADE_MS = 200

/** How far the controls rise into place as they fade in. */
private val CONTROLS_RISE = 10.dp

/** The controls fade in and out over this long (and the subtitles' lift settles over as long once they are gone). */
private const val CONTROLS_FADE_MS = 200

/**
 * How far the subtitles are lifted over the controls (1: clear of them, 0: at rest), for words and pictures alike: up at
 * once as the controls show; down only once the controls have faded out ([controlsFade] at 0), then settling over the
 * controls' own fade time and ease. No frame shows a cue over the controls while any of them shows. (It came down at once
 * as they began to fade, and lay over the button row for their fade.)
 */
@Composable
internal fun rememberCueLift(
    controlsShown: Boolean,
    controlsFade: androidx.compose.animation.core.Animatable<Float, androidx.compose.animation.core.AnimationVector1D>,
): androidx.compose.runtime.State<Float> {
    val lift = remember { androidx.compose.animation.core.Animatable(if (controlsShown) 1f else 0f) }
    LaunchedEffect(controlsShown) {
        if (controlsShown) {
            lift.snapTo(1f)
        } else {
            androidx.compose.runtime.snapshotFlow { controlsFade.value }.first { it <= 0f }
            lift.animateTo(0f, androidx.compose.animation.core.tween(CONTROLS_FADE_MS, easing = com.snacks.player.tv.ui.Settle))
        }
    }
    return lift.asState()
}

@OptIn(UnstableApi::class)
@Composable
fun PlayerScreen(graph: AppGraph, navigator: Navigator, entry: Entry, play: PlayRequest) {
    // Closed (popped: its view models released at once) but still composed for its last frame: nothing more. Asking for
    // its view model then made a new one in the released store, a second player (and a session) nothing ever released.
    if (navigator.stack.none { it === entry }) return
    val context = LocalContext.current
    val app = context.applicationContext as Application
    val vm = viewModel { PlayerViewModel(app, graph, play) { !entry.released && navigator.stack.any { it === entry } } }
    val state by vm.state.collectAsState()
    val subtitleSettings = graph.settings.collectAsState().value
    val base = graph.auth.serverBase

    // Wanted: the controls come with the first frame (and any key after it); before that only the start-up loader shows.
    var controls by remember { mutableStateOf(true) }
    val wait = state.wait
    val layer = com.snacks.player.tv.playback.PlayerLayers.layer(
        firstFrame = !state.starting,
        waiting = state.buffering || wait != null,
        controlsWanted = controls,
        error = state.error != null,
    )
    val controlsShown = layer == com.snacks.player.tv.playback.PlayerLayers.Layer.Controls
    // The controls' fade (KeptControls), and the subtitles' lift over them, which follows it (rememberCueLift).
    val controlsFade = remember { androidx.compose.animation.core.Animatable(0f) }
    val cueLift = rememberCueLift(controlsShown, controlsFade)
    val offersShown = (state.offerBack || state.offerTryNow) && state.error == null && !controlsShown
    var panel by remember { mutableStateOf(Panel.None) }
    // The open menu's motion (one owner): the panel eases in and out on its clock, and the dim behind it with it. A close
    // eases out first; then the menu goes and its choice takes effect, and it always finishes.
    val menuScope = androidx.compose.runtime.rememberCoroutineScope()
    val menuMotion = remember { com.snacks.player.tv.ui.MenuMotion(menuScope) }
    val closeMenu: (after: () -> Unit) -> Unit = { after ->
        if (panel != Panel.None) {
            menuMotion.close {
                panel = Panel.None
                after()
            }
        }
    }
    var lastInput by remember { mutableLongStateOf(System.currentTimeMillis()) }
    // Scrubbing previews a position (with its trickplay thumbnail) and seeks once the remote rests, on a held key's release,
    // or on Select. One gesture for the timeline and the screen's own keys (a hold begun with the controls hidden carries on
    // on the timeline once it has focus): playback/Scrub.kt, the desktop player's accelerating steps.
    var previewMs by remember { mutableStateOf<Long?>(null) }
    val scrub = remember { com.snacks.player.tv.playback.Scrub() }
    // Each press restarts the rest before a preview is committed, even one that leaves it where it was (held at either end).
    var scrubPresses by remember { mutableIntStateOf(0) }
    /** A press of the scrub: [dir] −1 or +1, the remote's [key] (its times); [leastMs], the key's own step (Fast-forward's 30 s). */
    val scrubTo: (Int, android.view.KeyEvent, Long) -> Unit = { dir, key, leastMs ->
        lastInput = System.currentTimeMillis()
        if (previewMs == null) scrub.commit() // nothing previewed: the next press starts from the playhead
        previewMs = scrub.press(dir, previewMs ?: state.positionMs, state.durationMs, key.repeatCount > 0, key.eventTime, leastMs, key.downTime)
        scrubPresses++
    }
    /** The preview, if any, played from: the scrub ends. */
    val commitPreview: () -> Unit = {
        val target = previewMs
        scrub.commit()
        previewMs = null
        if (target != null) vm.seekTo(target)
    }
    val rootFocus = remember { FocusRequester() }
    val scrubFocus = remember { FocusRequester() }

    val exit = {
        vm.stop()
        navigator.popIfTop(entry)
    }
    // Back dismisses an end-of-title card only while it shows (set below, once its visibility is worked out): an Up Next
    // card armed behind the paused controls is not there, and Back "dismissing" it did nothing a viewer could see.
    val endCardShown = remember { booleanArrayOf(false) }
    // Only while the player is the screen on top: once it has closed (still composed for a frame or two), a Back pressed at
    // once goes to the screen it came back to, not to this player (whose exit then did nothing).
    BackHandler(enabled = navigator.top.id == entry.id) {
        when {
            // (A menu already easing out takes no second close: the Back goes on as a slow one would, the menu gone.)
            panel != Panel.None && !menuMotion.closing -> closeMenu {}
            previewMs != null -> {
                scrub.cancel()
                previewMs = null
            }
            endCardShown[0] -> vm.dismissEnd()
            else -> exit()
        }
    }
    LaunchedEffect(state.finished) {
        if (state.finished) navigator.popIfTop(entry)
    }
    // Up Next: this playback ends and the next episode's replaces it (Back from it returns to where this one came from).
    LaunchedEffect(state.playNext) {
        val next = state.playNext ?: return@LaunchedEffect
        navigator.popIfTop(entry)
        navigator.push(Screen.Player(next))
    }
    // No cursor ticks over a film (NavSound).
    DisposableEffect(Unit) {
        com.snacks.player.tv.ui.NavSound.playerShown(true)
        onDispose { com.snacks.player.tv.ui.NavSound.playerShown(false) }
    }
    // Leaving the app (Home button, input switch, screen off) ends the session: nothing is left holding a stream slot.
    val lifecycle = (context as? ComponentActivity)?.lifecycle
    DisposableEffect(lifecycle) {
        val observer = LifecycleEventObserver { _, event -> if (event == Lifecycle.Event.ON_STOP) exit() }
        lifecycle?.addObserver(observer)
        onDispose { lifecycle?.removeObserver(observer) }
    }
    LaunchedEffect(controls, lastInput, state.playing, panel, previewMs) {
        if (controls && state.playing && panel == Panel.None && previewMs == null) {
            delay(HIDE_AFTER_MS)
            controls = false
        }
    }
    LaunchedEffect(previewMs, scrubPresses) {
        if (previewMs == null) return@LaunchedEffect
        delay(PREVIEW_COMMIT_MS)
        commitPreview()
    }
    val upNextShown = com.snacks.player.tv.playback.PlayerLayers.upNextShown(
        upNext = state.overlay == EndOfTitle.Overlay.UpNext && state.next != null && panel == Panel.None && state.error == null,
        layer = layer,
        offers = offersShown,
    )
    androidx.compose.runtime.SideEffect {
        endCardShown[0] = com.snacks.player.tv.playback.PlayerLayers.backDismissesEnd(
            state.overlay, upNextShown,
            creditsOffered = !controlsShown && state.error == null && panel == Panel.None && state.skipIntro == null,
        )
    }
    LaunchedEffect(controlsShown, state.error, upNextShown) {
        delay(16)
        runCatching {
            when {
                state.error != null -> Unit
                controlsShown -> scrubFocus.requestFocusIfAttached()
                upNextShown -> Unit
                else -> rootFocus.requestFocusIfAttached()
            }
        }
    }

    Box(
        Modifier
            .fillMaxSize()
            .background(Color.Black)
            .onPreviewKeyEvent { event ->
                // A held key's release plays from its preview at once (taken here: the hold may have begun on this screen
                // and gone on on the timeline). Taps wait for the remote to rest.
                if (event.type == KeyEventType.KeyUp && scrub.held && previewMs != null && event.key in SCRUB_KEYS) commitPreview()
                if (event.type != KeyEventType.KeyDown) return@onPreviewKeyEvent false
                lastInput = System.currentTimeMillis()
                when (event.key) {
                    Key.MediaPlayPause -> { vm.togglePlay(); controls = true; true }
                    Key.MediaPlay -> { vm.play(); controls = true; true }
                    Key.MediaPause -> { vm.pause(); controls = true; true }
                    Key.MediaFastForward, Key.MediaRewind -> {
                        val forward = event.key == Key.MediaFastForward
                        val step = if (forward) FAST_FORWARD_MS else SEEK_STEP_MS
                        val repeat = event.nativeKeyEvent.repeatCount > 0
                        // A press jumps at once, as before; held (or pressed while a preview is on), it scrubs the preview,
                        // faster the longer it is held, and plays from there on its release.
                        if (!repeat && previewMs == null) vm.seekBy(if (forward) step else -step)
                        else scrubTo(if (forward) 1 else -1, event.nativeKeyEvent, step)
                        controls = true
                        true
                    }
                    else -> when {
                        state.error != null || panel != Panel.None || controlsShown || offersShown -> false
                        // The Up Next card's buttons take Select and the arrows (Play now, Watch credits).
                        com.snacks.player.tv.playback.PlayerLayers.cardTakesKeys(upNextShown, controlsShown) && event.key != Key.DirectionUp && event.key != Key.DirectionDown -> false
                        // Before the first frame (and while the picture waits) the keys only ask for the controls later.
                        layer == com.snacks.player.tv.playback.PlayerLayers.Layer.Starting && com.snacks.player.tv.playback.PlayerLayers.startingTakes(event.key) -> { controls = true; true }
                        event.key == Key.DirectionCenter || event.key == Key.Enter -> {
                            // With the controls hidden, Select acts on what is offered: Skip Intro, Up Next, Skip Credits
                            // (once: a held Select's repeat is taken and does nothing more).
                            if (event.nativeKeyEvent.repeatCount > 0) return@onPreviewKeyEvent true
                            when {
                                state.skipIntro != null -> vm.skipIntro()
                                state.overlay == EndOfTitle.Overlay.SkipCredits -> vm.skipCredits()
                                else -> controls = true
                            }
                            true
                        }
                        // A press jumps 10 s at once; held, it scrubs the preview (the timeline takes over once it has focus).
                        event.key == Key.DirectionLeft || event.key == Key.DirectionRight -> {
                            val dir = if (event.key == Key.DirectionLeft) -1 else 1
                            if (event.nativeKeyEvent.repeatCount == 0) vm.seekBy(dir * SEEK_STEP_MS)
                            else scrubTo(dir, event.nativeKeyEvent, 0L)
                            controls = true
                            true
                        }
                        event.key == Key.DirectionUp || event.key == Key.DirectionDown -> { controls = true; true }
                        else -> false
                    }
                }
            }
            .focusHandle(rootFocus)
            .focusable(),
    ) {
        AndroidView(
            factory = { viewContext ->
                PlayerView(viewContext).apply {
                    useController = false
                    player = vm.player
                    isFocusable = false
                    isFocusableInTouchMode = false
                    keepScreenOn = true
                    resizeMode = AspectRatioFrameLayout.RESIZE_MODE_FIT
                    setShutterBackgroundColor(android.graphics.Color.BLACK)
                }
            },
            update = { view ->
                // Cues are drawn by SubtitleCues below (one style with the Settings preview); the view's own are hidden.
                view.subtitleView?.visibility = android.view.View.GONE
            },
            onRelease = { view -> view.player = null },
            modifier = Modifier.fillMaxSize(),
        )

        // Subtitles (player.css .sub-region--bottom): centred 7 % above the bottom, 6 % in from the sides, lifted above the
        // controls while they show; sized and styled by the same function as the Settings preview.
        androidx.compose.foundation.layout.BoxWithConstraints(Modifier.fillMaxSize()) {
            val heightPx = with(androidx.compose.ui.platform.LocalDensity.current) { maxHeight.toPx() }
            val cueStyle = com.snacks.player.tv.data.SubtitleStyle.player(subtitleSettings, heightPx)
            // With the controls up, a picture that would reach under them rises clear of them, as the words rise (to the same line:
            // their foot over the controls' top), at once as the words do; one placed high (a sign) stays where the file put it.
            // (Lifted as far as the controls' presence says: rememberCueLift, read as it is drawn.)
            val liftTo = heightPx - with(androidx.compose.ui.platform.LocalDensity.current) { (maxHeight * 0.07f + 120.dp).toPx() }
            SubtitlePictures(state.cues.filterIsInstance<com.snacks.player.tv.playback.ShownCue.Picture>(), state.videoAspect, liftTo) { cueLift.value }
            Column(
                Modifier.align(Alignment.BottomCenter)
                    .padding(start = maxWidth * 0.06f, end = maxWidth * 0.06f, bottom = maxHeight * 0.07f)
                    .graphicsLayer { translationY = -120.dp.toPx() * cueLift.value },
                horizontalAlignment = Alignment.CenterHorizontally,
            ) {
                state.cues.filterIsInstance<com.snacks.player.tv.playback.ShownCue.Words>().forEach { cue ->
                    com.snacks.player.tv.ui.SubtitleCue(com.snacks.player.tv.ui.cueText(cue.text), cueStyle)
                }
            }
        }

        // The start-up screen gives way to the first frame with a fade (never a cut).
        AnimatedVisibility(
            visible = layer == com.snacks.player.tv.playback.PlayerLayers.Layer.Starting,
            enter = fadeIn(androidx.compose.animation.core.tween(200, easing = com.snacks.player.tv.ui.EaseOut)),
            exit = fadeOut(androidx.compose.animation.core.tween(400, easing = com.snacks.player.tv.ui.Settle)),
        ) {
            StartUp(base, state, play.title, (state.notice ?: wait?.title) ?: "Starting", wait?.text, offersShown, vm::tryNow, exit)
        }
        // The waiting picture fades in and out over the video.
        AnimatedVisibility(
            visible = layer == com.snacks.player.tv.playback.PlayerLayers.Layer.Waiting,
            enter = fadeIn(androidx.compose.animation.core.tween(220, easing = com.snacks.player.tv.ui.EaseOut)),
            exit = fadeOut(androidx.compose.animation.core.tween(220, easing = com.snacks.player.tv.ui.EaseOut)),
            modifier = Modifier.align(Alignment.Center),
        ) {
            // The waiting picture says why (status-model.js), and after 10 s offers Back, and Try now where it helps.
            Column(Modifier.align(Alignment.Center).width(560.dp), horizontalAlignment = Alignment.CenterHorizontally) {
                // The ring (player.css:174-179): 103.5 px, a 3 px border at .22 with a white top; the lines on one dark
                // plate, black .6, r 12 (player.css:201-220), the title body 21.6 px medium.
                Spinner(size = 52.dp, stroke = 1.5.dp)
                val title = state.notice ?: wait?.title
                if (title != null || wait?.text != null) {
                    Spacer(Modifier.height(6.dp))
                    Column(
                        Modifier.clip(RoundedCornerShape(6.dp)).background(Color(0x99000000)).padding(horizontal = 14.dp, vertical = 5.dp),
                        horizontalAlignment = Alignment.CenterHorizontally,
                    ) {
                        title?.let { Text(it, style = MaterialTheme.typography.bodyMedium.copy(fontSize = 10.8.sp, fontWeight = androidx.compose.ui.text.font.FontWeight.Medium), color = Palette.Text) }
                        wait?.text?.let { Text(it, style = MaterialTheme.typography.bodyMedium.copy(fontSize = 10.sp), color = Palette.Text2) }
                    }
                }
                if (offersShown) {
                    Spacer(Modifier.height(48.dp))
                    Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                        if (state.offerTryNow) PillButton("Try now", onClick = vm::tryNow, primary = true, modifier = Modifier.initialFocus(true))
                        PillButton("Back", onClick = exit, modifier = Modifier.initialFocus(!state.offerTryNow))
                    }
                }
            }
        }

        // A menu open: the picture dims a little behind it, on the menu's own clock (in with the panel, out with it), so the
        // menu reads as on top. Always there, drawn only while it shows: read in its layer, no recomposition per frame.
        Box(Modifier.fillMaxSize().graphicsLayer { alpha = menuMotion.clock.floatValue }.drawBehind { if (menuMotion.clock.floatValue > 0f) drawRect(Color(0x59000000)) })

        if (com.snacks.player.tv.playback.PlayerLayers.ringWithControls(layer, state.buffering || wait != null)) {
            Spinner(Modifier.align(Alignment.Center), size = 48.dp)
        }

        if (state.muted) {
            Text(
                "Muted (debug)",
                modifier = Modifier.align(Alignment.TopEnd).padding(20.dp).clip(RoundedCornerShape(50)).background(Color(0x99000000)).padding(horizontal = 12.dp, vertical = 5.dp),
                style = MaterialTheme.typography.labelMedium,
                color = Palette.Text2,
            )
        }

        // What Select does with the controls hidden, bottom right (Netflix's place for it).
        val offer = when {
            controlsShown || state.error != null || panel != Panel.None -> null
            state.skipIntro != null -> "Skip intro"
            state.overlay == EndOfTitle.Overlay.SkipCredits -> "Skip credits"
            else -> null
        }
        // Skip intro / Skip credits: eased in from a little below, out with a fade.
        val lastOffer = remember { mutableStateOf<String?>(null) }
        if (offer != null) lastOffer.value = offer
        AnimatedVisibility(
            visible = offer != null,
            enter = fadeIn(androidx.compose.animation.core.tween(240, easing = com.snacks.player.tv.ui.EaseOut)) +
                androidx.compose.animation.slideInVertically(androidx.compose.animation.core.tween(280, easing = com.snacks.player.tv.ui.EaseOut)) { it / 3 },
            exit = fadeOut(androidx.compose.animation.core.tween(180, easing = com.snacks.player.tv.ui.EaseOut)),
            modifier = Modifier.align(Alignment.BottomEnd).padding(end = 48.dp, bottom = 56.dp),
        ) {
            lastOffer.value?.let { OfferPill(it) }
        }

        LaunchedEffect(upNextShown) { vm.endCardShown(upNextShown) }
        // Up Next: eased in from the right, out with a fade.
        AnimatedVisibility(
            visible = upNextShown,
            enter = fadeIn(androidx.compose.animation.core.tween(260, easing = com.snacks.player.tv.ui.EaseOut)) +
                androidx.compose.animation.slideInHorizontally(androidx.compose.animation.core.tween(320, easing = com.snacks.player.tv.ui.EaseOut)) { it / 6 },
            exit = fadeOut(androidx.compose.animation.core.tween(200, easing = com.snacks.player.tv.ui.EaseOut)),
            modifier = Modifier.align(Alignment.BottomEnd).padding(end = 48.dp, bottom = 48.dp),
        ) {
            UpNextCard(base, state, onPlayNow = vm::playNext, onCredits = vm::dismissEnd)
        }

        // (Timing builds, `keepcontrols`:) the controls stay composed once shown, unseen at alpha 0 while hidden, and their
        // menus are built once per playback while the controls are hidden; otherwise they leave and are built at each show.
        val keepControls = com.snacks.player.tv.PerfSwitches.keepControls
        val controlsBody: @Composable () -> Unit = {
            Controls(
                menusWhen = !keepControls || !controlsShown,
                base = base,
                play = play,
                state = state,
                previewMs = previewMs,
                scrubFocus = scrubFocus,
                onToggle = {
                    if (previewMs != null) commitPreview() else vm.togglePlay()
                },
                onScrub = { dir, key -> scrubTo(dir, key, 0L) },
                panel = panel,
                menuMotion = menuMotion,
                onPanel = { if (!menuMotion.closing) panel = it },
                // A choice: the menu eases out first, then the choice takes effect (as before).
                onPick = { which, option ->
                    closeMenu {
                        when (which) {
                            Panel.Audio -> vm.selectAudio(option.id)
                            Panel.Subtitles -> vm.selectSubtitle(option.id)
                            Panel.Speed -> vm.setSpeed(com.snacks.player.tv.playback.SpeedMenu.parse(option.id))
                            else -> Unit
                        }
                        controls = true
                    }
                },
                onQuality = { action ->
                    closeMenu {
                        vm.chooseQuality(action)
                        controls = true
                    }
                },
                onSeek = { delta -> vm.seekBy(delta) },
            )
        }
        if (!keepControls) {
            // (Timing builds' controls: their fade as AnimatedVisibility's, for the subtitles' lift to follow.)
            LaunchedEffect(controlsShown) { controlsFade.animateTo(if (controlsShown) 1f else 0f, androidx.compose.animation.core.tween(CONTROLS_FADE_MS, easing = com.snacks.player.tv.ui.Settle)) }
            AnimatedVisibility(
                visible = controlsShown,
                enter = fadeIn(androidx.compose.animation.core.tween(200, easing = com.snacks.player.tv.ui.Settle)),
                exit = fadeOut(androidx.compose.animation.core.tween(200, easing = com.snacks.player.tv.ui.Settle)),
                modifier = Modifier.align(Alignment.BottomCenter),
            ) {
                // The controls rise a little into place as they fade in, and settle back down as they go (a layer offset, no relayout).
                val rise by transition.animateFloat(transitionSpec = { androidx.compose.animation.core.tween(200, easing = com.snacks.player.tv.ui.Settle) }, label = "controlsRise") { if (it == androidx.compose.animation.EnterExitState.Visible) 0f else 1f }
                Box(Modifier.graphicsLayer { translationY = rise * CONTROLS_RISE.toPx() }) { controlsBody() }
            }
        } else {
            KeptControls(controlsShown, Modifier.align(Alignment.BottomCenter), controlsFade, controlsBody)
        }

        state.error?.let { message ->
            // One of the dialogs, as "Exit Snacks?" is: the picture dimmed, the panel (16 dp, its hairline and deep shadow) as
            // wide as its words need, the title and the reason centred, the action under them.
            Box(Modifier.fillMaxSize().background(Color(0xB3040507)), contentAlignment = Alignment.Center) {
                val shape = RoundedCornerShape(16.dp)
                Column(
                    Modifier.widthIn(min = 300.dp, max = 520.dp)
                        .shadow(24.dp, shape)
                        .background(Palette.Surface3, shape)
                        .border(0.5.dp, Palette.Hairline, shape)
                        .padding(horizontal = 28.dp, vertical = 24.dp),
                    horizontalAlignment = Alignment.CenterHorizontally,
                ) {
                    Text("Can't play this right now", style = MaterialTheme.typography.headlineSmall, color = Palette.Text)
                    Spacer(Modifier.height(10.dp))
                    Text(message, style = MaterialTheme.typography.bodyMedium, color = Palette.Text2, textAlign = androidx.compose.ui.text.style.TextAlign.Center)
                    Spacer(Modifier.height(20.dp))
                    PillButton("Back", onClick = exit, primary = true, modifier = Modifier.initialFocus(true))
                }
            }
        }
    }
}

@Composable
private fun OfferPill(text: String, modifier: Modifier = Modifier) {
    Row(
        // A soft shadow and a dark hairline keep the white pill's edge on pale video.
        modifier
            .shadow(10.dp, RoundedCornerShape(50))
            .clip(RoundedCornerShape(50))
            .background(Color(0xF2F4F5F8))
            .border(0.5.dp, Color(0x33000000), RoundedCornerShape(50))
            .padding(horizontal = 22.dp, vertical = 11.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Text(text, style = MaterialTheme.typography.labelLarge, color = Palette.Canvas)
        Spacer(Modifier.width(10.dp))
        Text("Select", style = MaterialTheme.typography.labelMedium, color = Color(0x9907080C))
    }
}

/**
 * The file's own subtitle pictures (PGS, Direct Play): each where the file places it in the video's picture (fitted to
 * the screen as the video is: [aspect], 0 when not known, the whole screen), at its own size. With the controls up
 * ([liftTo]: the line their foot must clear, as the words' foot), one that reaches below it rises clear, whole.
 */
@Composable
internal fun SubtitlePictures(pictures: List<com.snacks.player.tv.playback.ShownCue.Picture>, aspect: Float, liftTo: Float? = null, lift: () -> Float = { 1f }) {
    if (pictures.isEmpty()) return
    val images = remember(pictures) { pictures.map { it to it.bitmap.asImageBitmap() } }
    androidx.compose.foundation.Canvas(Modifier.fillMaxSize()) {
        val screenW = size.width
        val screenH = size.height
        val videoW = if (aspect > 0f && screenW / screenH > aspect) screenH * aspect else screenW
        val videoH = if (aspect > 0f && screenW / screenH <= aspect) screenW / aspect else screenH
        val originX = (screenW - videoW) / 2f
        val originY = (screenH - videoH) / 2f
        for ((picture, image) in images) {
            val width = picture.width * videoW
            val height = picture.height?.let { it * videoH } ?: (width * image.height / image.width)
            val top = originY + picture.top * videoH
            // Raised whole (same size, same pixels) so its foot clears [liftTo]; never moved down, never one placed above it.
            // ([lift]: how far it is lifted now, 1 with the controls up, 0 at rest; read as it is drawn.)
            val rise = if (liftTo != null && top + height > liftTo) (top + height - liftTo) * lift() else 0f
            drawImage(
                image,
                dstOffset = androidx.compose.ui.unit.IntOffset(Math.round(originX + picture.left * videoW), Math.round(top - rise)),
                dstSize = androidx.compose.ui.unit.IntSize(Math.round(width), Math.round(height)),
            )
        }
    }
}

/** Up Next: the next episode's still, its code and title, and the countdown when it starts by itself. */
/**
 * Up Next (player.css:749-836): a 809 px card, r 20, the popover shadow; the still (352 px) with a 4 px white bar filling
 * along its foot over the countdown; the caps eyebrow "NEXT EPISODE IN 9 S", the episode's name, "S1 · E2 · 1 min", and
 * Play now (primary, current) and Watch credits.
 */
@Composable
internal fun UpNextCard(base: String?, state: PlayerViewModel.State, onPlayNow: () -> Unit, onCredits: () -> Unit, modifier: Modifier = Modifier) {
    val next = state.next ?: return
    val total = remember(next.id) { mutableStateOf<Int?>(null) }
    if (total.value == null && state.countdown != null) total.value = state.countdown
    val fraction = total.value?.let { all -> state.countdown?.let { 1f - it.toFloat() / all.coerceAtLeast(1) } } ?: 0f
    // The dialogs' panel: 16 dp corners (the still's 6 plus the 10 round it), the hairline, the soft shadow.
    val shape = RoundedCornerShape(16.dp)
    Row(
        // As wide as its content (the buttons or the title), so its right padding matches its left; capped for long titles.
        // (Its name for the tests, which check its far edges.)
        modifier
            .testTag("up-next")
            .widthIn(max = 520.dp)
            .width(androidx.compose.foundation.layout.IntrinsicSize.Max)
            .shadow(16.dp, shape)
            .clip(shape)
            .background(Palette.Surface3)
            .border(0.5.dp, Palette.Hairline, shape)
            .padding(10.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Box(Modifier.width(176.dp).height(99.dp).clip(RoundedCornerShape(6.dp)).background(Palette.Surface4)) {
            // Its still, else its show's picture as the episode list falls back to it (the show of the episode playing, when
            // the next one names none); with none, the cards' own art for a title without a picture, under it.
            val still = next.artwork.thumb ?: next.artwork.backdrop ?: next.grandparent?.artwork?.backdrop
                ?: state.art?.grandparent?.artwork?.backdrop ?: state.art?.artwork?.backdrop
            // (A still that will not load is as none: the designed card with the show's name.)
            var stillFailed by remember(still) { mutableStateOf(false) }
            com.snacks.player.tv.ui.FallbackArt(next.grandparent?.title ?: state.art?.grandparent?.title ?: next.title, Modifier.fillMaxSize(), showTitle = still == null || stillFailed, glyph = "tv")
            AsyncImage(
                model = Artwork.url(base, still, 342),
                contentDescription = next.title,
                contentScale = ContentScale.Crop,
                onError = { stillFailed = true },
                modifier = Modifier.fillMaxSize(),
            )
            Box(Modifier.align(Alignment.BottomStart).fillMaxWidth(fraction.coerceIn(0f, 1f)).height(2.dp).background(Color.White))
        }
        Spacer(Modifier.width(12.dp))
        Column(Modifier.weight(1f)) {
            Text(
                (state.countdown?.let { "Next episode in $it" } ?: "Next episode").uppercase(),
                style = androidx.compose.ui.text.TextStyle(fontFamily = com.snacks.player.tv.ui.Inter, fontWeight = androidx.compose.ui.text.font.FontWeight.Bold, fontSize = 6.9.sp, letterSpacing = 0.08.em),
                // The menus' caps label.
                color = Palette.Text3,
            )
            Spacer(Modifier.height(4.dp))
            CutText(next.title, style = MaterialTheme.typography.titleMedium.copy(fontSize = 13.65.sp, fontWeight = androidx.compose.ui.text.font.FontWeight.SemiBold), color = Palette.Text, maxLines = 1)
            val meta = listOfNotNull(
                next.parentIndex?.let { "S$it" }, next.index?.let { "E$it" },
                (next.runtimeMinutes ?: next.durationSeconds?.let { (it / 60).toInt() })?.let { "${it.coerceAtLeast(1)} min" },
            ).joinToString(" · ")
            if (meta.isNotEmpty()) CutText(meta, style = MaterialTheme.typography.bodyMedium.copy(fontSize = 10.8.sp), color = Palette.Text2, maxLines = 1)
            Spacer(Modifier.height(10.dp))
            // Spaced as the dialogs' actions ("Exit Snacks?").
            Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                PillButton("Play now", onClick = onPlayNow, primary = true, icon = "play", padding = 12.dp, modifier = Modifier.initialFocus(true))
                PillButton("Watch credits", onClick = onCredits, padding = 12.dp)
            }
        }
    }
}

/**
 * (Timing builds, `keepcontrols`:) the controls composed from their first show on and kept: they fade in and rise into
 * place as before (200 ms), fade and settle out the same way, and while hidden they stay laid out but unseen (alpha 0)
 * and out of focus's reach, so the next show builds nothing.
 */
@kotlin.OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
@Composable
internal fun KeptControls(
    shown: Boolean,
    modifier: Modifier,
    /** Its fade, 0 to 1 (the subtitles' lift follows it: rememberCueLift). */
    fade: androidx.compose.animation.core.Animatable<Float, androidx.compose.animation.core.AnimationVector1D>,
    content: @Composable () -> Unit,
) {
    val kept = remember { mutableStateOf(false) }
    if (shown && !kept.value) androidx.compose.runtime.SideEffect { kept.value = true }
    LaunchedEffect(shown) { fade.animateTo(if (shown) 1f else 0f, androidx.compose.animation.core.tween(CONTROLS_FADE_MS, easing = com.snacks.player.tv.ui.Settle)) }
    if (!shown && !kept.value) return
    val open = androidx.compose.runtime.rememberUpdatedState(shown)
    Box(
        modifier
            .focusProperties { enter = { if (open.value) FocusRequester.Default else FocusRequester.Cancel } }
            .focusGroup()
            .graphicsLayer { alpha = fade.value },
    ) {
        Box(Modifier.graphicsLayer { translationY = (1f - fade.value) * CONTROLS_RISE.toPx() }) { content() }
    }
}

@Composable
internal fun Controls(
    base: String?,
    play: PlayRequest,
    state: PlayerViewModel.State,
    previewMs: Long?,
    scrubFocus: FocusRequester,
    onToggle: () -> Unit,
    onScrub: (dir: Int, key: android.view.KeyEvent) -> Unit,
    panel: Panel,
    menuMotion: com.snacks.player.tv.ui.MenuMotion,
    onPanel: (Panel) -> Unit,
    onPick: (Panel, com.snacks.player.tv.playback.MenuOption) -> Unit,
    onSeek: (Long) -> Unit,
    onQuality: (com.snacks.player.tv.playback.QualityAction?) -> Unit = {},
    /** Whether the menus may be built ahead now (always, unless `keepcontrols` waits for the controls to be hidden). */
    menusWhen: Boolean = true,
) {
    // Down from the timeline lands on play/pause (the nearest button below it was Audio, in the right-hand group).
    val playFocus = remember { FocusRequester() }
    // The desktop player chrome (player.css, TV): the title and its meta at the top left over the top scrim; the time,
    // the timeline and the time left on one line; the play disc and the track buttons under it.
    Box(Modifier.fillMaxSize()) {
        // The scrims (player.css:281-290): top 276 px, black .62 → .3 → clear; bottom 414 px, black .86 → .6 at 40 % → clear.
        Box(Modifier.fillMaxWidth().height(138.dp).background(Brush.verticalGradient(0f to Color(0x9E000000), 0.5f to Color(0x4D000000), 1f to Color.Transparent)))
        Box(Modifier.align(Alignment.BottomCenter).fillMaxWidth().height(207.dp).background(Brush.verticalGradient(0f to Color.Transparent, 0.6f to Color(0x99000000), 1f to Color(0xDB000000))))
        Column(
            Modifier.fillMaxWidth().padding(start = 32.dp, end = 32.dp, top = 22.dp, bottom = 40.dp),
        ) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text("\u2190", style = MaterialTheme.typography.headlineSmall, color = Palette.Text)
                Spacer(Modifier.width(22.dp))
                Column {
                    CutText(play.title, style = MaterialTheme.typography.headlineSmall.copy(fontWeight = androidx.compose.ui.text.font.FontWeight.Bold), color = Palette.Text, maxLines = 1)
                    // The meta under the title (player.css:319-328): "2024 · PG-13" for a film, the episode for a show.
                    val meta = play.subtitle ?: state.art?.let { art -> listOfNotNull(art.year?.toString(), art.contentRating).joinToString(" · ").ifBlank { null } }
                    meta?.let { CutText(it, style = MaterialTheme.typography.bodyMedium.copy(fontSize = 10.8.sp), color = Palette.Text2, maxLines = 1) }
                }
            }
        }
        if (com.snacks.player.tv.playback.PlayerLayers.pausedGlyph(com.snacks.player.tv.playback.PlayerLayers.Layer.Controls, state.playWhenReady, state.buffering)) {
            // Paused: the play disc in the middle (only with the controls, which never show before the first frame).
            Box(Modifier.align(Alignment.Center).size(50.dp).clip(CircleShape).background(Color(0x73000000)), contentAlignment = Alignment.Center) {
                PlayGlyph(Palette.Text, size = 16.dp)
            }
        }
        Column(
            Modifier
                .align(Alignment.BottomCenter)
                .fillMaxWidth()
                // The foot clears the 54 px bottom margin with a focused button's platter (play/pause is the tallest).
                .padding(start = 25.dp, end = 25.dp, top = 80.dp, bottom = 30.dp),
        ) {
            // While a menu is open (it rises from its button over the timeline), the timeline, its times and the notes above
            // it fade out, so nothing shows cut off at the menu's edges (as the stage's words under Home's quick menu, with
            // its ease), and fade back as it closes. Followed and read in the layer: the fade recomposes nothing.
            val menuOpen by androidx.compose.runtime.rememberUpdatedState(panel != Panel.None)
            val chrome = remember { androidx.compose.animation.core.Animatable(1f) }
            LaunchedEffect(chrome) {
                androidx.compose.runtime.snapshotFlow { menuOpen }.collect { open ->
                    launch { chrome.animateTo(if (open) 0f else 1f, androidx.compose.animation.core.tween(MENU_UNDER_FADE_MS, easing = com.snacks.player.tv.ui.Settle)) }
                }
            }
            Column(Modifier.testTag("player-timeline").graphicsLayer { alpha = chrome.value }) {
            state.notice?.let { Text(it, style = MaterialTheme.typography.labelMedium, color = Palette.Danger) }
            state.qualityNote?.let { Text(it, style = MaterialTheme.typography.labelMedium, color = Palette.Text2) }
            val manifest = state.trickplay
            if (previewMs != null && manifest != null) {
                PreviewThumb(base, manifest, previewMs, state.durationMs)
                Spacer(Modifier.height(8.dp))
            }
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text(clock(previewMs ?: state.positionMs), modifier = Modifier.width(SCRUB_LABEL), style = MaterialTheme.typography.bodyMedium.copy(fontSize = 10.sp), color = Palette.Text)
                Box(Modifier.weight(1f)) { Scrubber(state, previewMs, scrubFocus, onToggle, onScrub, down = playFocus) }
                Text(
                    "-" + clock((state.durationMs - (previewMs ?: state.positionMs)).coerceAtLeast(0)),
                    modifier = Modifier.width(SCRUB_LABEL),
                    style = MaterialTheme.typography.bodyMedium.copy(fontSize = 10.sp),
                    color = Palette.Text,
                    textAlign = androidx.compose.ui.text.style.TextAlign.End,
                )
            }
            }
            Spacer(Modifier.height(10.dp))
            Row(horizontalArrangement = Arrangement.spacedBy(10.dp), verticalAlignment = Alignment.CenterVertically) {
                // Icon-only player buttons, bare at rest, the white platter when current (player.css:357-402): play, −10,
                // +10; at the right the audio and subtitle menus, quality (its name with the sliders) and speed. Each
                // menu is a compact popover above its button; the chrome stays.
                PlayerButton("Play", if (state.playWhenReady) "pause" else "play", onToggle, size = 40.dp, iconSize = 24.dp, requester = playFocus)
                PlayerButton("Back 10 seconds", "back-ten", { onSeek(-SEEK_STEP_MS) })
                PlayerButton("Forward 10 seconds", "forward-ten", { onSeek(SEEK_STEP_MS) })
                Spacer(Modifier.weight(1f))
                // The menus are built ahead while the controls show (one a frame, once the controls have faded in),
                // closed and unseen, so opening one composes nothing; a menu asked for before its turn is built at once.
                // Their rows are kept from one tick to the next, so a built menu does not recompose as the clock runs.
                val built = remember { androidx.compose.runtime.mutableIntStateOf(0) }
                LaunchedEffect(menusWhen) {
                    if (!menusWhen || built.intValue >= 4) return@LaunchedEffect
                    kotlinx.coroutines.delay(MENUS_AHEAD_AFTER_MS)
                    while (built.intValue < 4) {
                        androidx.compose.runtime.withFrameNanos { }
                        built.intValue++
                    }
                }
                val pick by androidx.compose.runtime.rememberUpdatedState(onPick)
                val choose by androidx.compose.runtime.rememberUpdatedState(onQuality)
                fun rows(which: Panel, options: List<com.snacks.player.tv.playback.MenuOption>) =
                    options.map { option -> com.snacks.player.tv.ui.MenuEntry(option.label, checked = option.selected, hint = option.hint) { pick(which, option) } }
                val audioRows = remember(state.audio) { rows(Panel.Audio, state.audio) }
                val subtitleRows = remember(state.subtitles) { rows(Panel.Subtitles, state.subtitles) }
                val speedRows = remember(state.speed) { rows(Panel.Speed, com.snacks.player.tv.playback.SpeedMenu.options(state.speed)) }
                val qualityRows = remember(state.quality) {
                    state.quality.ifEmpty { listOf(com.snacks.player.tv.playback.QualityRow("q-auto", "Auto", null, true, null)) }
                        .map { row -> com.snacks.player.tv.ui.MenuEntry(row.label, checked = row.checked, hint = row.hint) { choose(row.action) } }
                }
                fun menu(which: Panel, order: Int, title: String, entries: List<com.snacks.player.tv.ui.MenuEntry>): @Composable () -> Unit = {
                    if (panel == which || built.intValue > order) {
                        com.snacks.player.tv.ui.MenuPanel(
                            label = title,
                            entries = entries,
                            motion = menuMotion,
                            above = true,
                            alignEnd = true,
                            open = panel == which,
                        )
                    }
                }
                // Audio: its own control (the sound tracks), apart from the subtitles.
                if (state.audio.isNotEmpty()) {
                    PlayerButton("Audio", "audio", { onPanel(Panel.Audio) }, menuOpen = panel == Panel.Audio, menu = menu(Panel.Audio, 0, "Audio", audioRows))
                }
                // Subtitles (CC): Off and the title's text subtitles.
                if (state.subtitles.isNotEmpty()) {
                    PlayerButton("Subtitles", "captions", { onPanel(Panel.Subtitles) }, menuOpen = panel == Panel.Subtitles, menu = menu(Panel.Subtitles, 1, "Subtitles", subtitleRows))
                }
                // Quality: always there, its label what is playing ("Auto · 1080p · Direct Play"); the menu offers Auto, the
                // file as it is, and the lower qualities the server makes on request.
                PlayerButton("Quality", "sliders", { onPanel(Panel.Quality) }, text = state.qualityLabel, menuOpen = panel == Panel.Quality, menu = menu(Panel.Quality, 2, "Quality", qualityRows))
                PlayerButton(
                    com.snacks.player.tv.playback.SpeedMenu.label(state.speed).let { if (it == "Normal") "Speed" else "Speed $it" }, "speed", { onPanel(Panel.Speed) },
                    menu = menu(Panel.Speed, 3, "Speed", speedRows),
                    menuOpen = panel == Panel.Speed,
                )
            }
        }
    }
}

/**
 * Before the first frame (chrome.js backdrop, player.css:94-160): the title's picture under a dark scrim, its logo (or
 * name) in the middle, and under it the status pill: the ring and "Starting" (two lines while the server is waited for),
 * then Try now and Back after 10 s. Nothing else shows: no controls, no glyphs.
 */
@Composable
private fun StartUp(base: String?, state: PlayerViewModel.State, name: String, title: String, text: String?, offers: Boolean, onTry: () -> Unit, onBack: () -> Unit) {
    val art = state.art
    Box(Modifier.fillMaxSize().background(Color.Black)) {
        val picture = art?.let { it.artwork.backdrop ?: it.show?.artwork?.backdrop ?: it.grandparent?.artwork?.backdrop }
        if (picture != null) {
            AsyncImage(model = Artwork.url(base, picture, 1280), contentDescription = null, contentScale = ContentScale.Crop, modifier = Modifier.fillMaxSize())
        }
        Box(
            Modifier.fillMaxSize().drawBehind {
                val center = androidx.compose.ui.geometry.Offset(size.width / 2, size.height / 2)
                drawContext.transform.scale(1f, 0.7f / 0.8f * size.height / size.width, center)
                drawRect(Brush.radialGradient(0f to Color(0x73000000), 1f to Color(0xD1000000), center = center, radius = size.width * 0.8f), topLeft = androidx.compose.ui.geometry.Offset(0f, -size.height), size = androidx.compose.ui.geometry.Size(size.width, size.height * 3))
                drawContext.transform.scale(1f, 0.8f / 0.7f * size.width / size.height, center)
                drawRect(Brush.verticalGradient(0.45f to Color.Transparent, 1f to Color(0xCC000000)))
            },
        )
        Column(Modifier.align(Alignment.Center), horizontalAlignment = Alignment.CenterHorizontally) {
            // The logo, or the name in display type when there is none (the request always names the title), so the
            // status pill always sits centred under something.
            val logo = art?.let { it.artwork.logo ?: it.show?.artwork?.logo ?: it.grandparent?.artwork?.logo }
            // (A logo that will not load is as none: the name.)
            var logoFailed by remember(logo) { mutableStateOf(false) }
            if (logo != null && !logoFailed) {
                AsyncImage(model = Artwork.url(base, logo, 780), contentDescription = name, contentScale = ContentScale.Fit, onError = { logoFailed = true }, modifier = Modifier.width(345.dp).height(81.dp))
            } else {
                CutText(
                    art?.show?.title ?: art?.grandparent?.title ?: name,
                    // (Its name for the tests, which check a logo that will not load shows it: nothing drawn changes.)
                    modifier = Modifier.widthIn(max = 600.dp).testTag("start-name"),
                    style = com.snacks.player.tv.ui.Type.DisplayXlTitle, color = Palette.Text, maxLines = 2,
                    textAlign = androidx.compose.ui.text.style.TextAlign.Center,
                )
            }
            Spacer(Modifier.height(16.dp))
            Row(
                Modifier.clip(RoundedCornerShape(50)).background(Color(0x99000000)).padding(start = 6.dp, end = 8.dp, top = 4.dp, bottom = 4.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Spinner(size = 14.dp, stroke = 1.dp)
                Spacer(Modifier.width(6.dp))
                Column {
                    Text(title, style = MaterialTheme.typography.bodyMedium.copy(fontSize = 10.8.sp, fontWeight = androidx.compose.ui.text.font.FontWeight.Medium), color = Palette.Text2)
                    text?.let { Text(it, style = MaterialTheme.typography.bodyMedium.copy(fontSize = 10.sp), color = Palette.Text3) }
                }
            }
            if (offers) {
                Spacer(Modifier.height(28.dp))
                Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                    if (state.offerTryNow) PillButton("Try now", onClick = onTry, primary = true, modifier = Modifier.initialFocus(true))
                    PillButton("Back", onClick = onBack, modifier = Modifier.initialFocus(!state.offerTryNow))
                }
            }
        }
    }
}

/**
 * A player button (player.css:357-402, TV 64 px; the play button 80 px): the icon bare at rest, the white platter with a
 * dark icon when current; [text] beside the icon makes it a text button (quality). [label] names it for the checks.
 */
@Composable
private fun PlayerButton(
    label: String,
    icon: String,
    onClick: () -> Unit,
    size: Dp = 32.dp,
    // 36 px glyphs in the 64 px platters: legible from the couch.
    iconSize: Dp = 18.dp,
    text: String? = null,
    menu: (@Composable () -> Unit)? = null,
    menuOpen: Boolean = false,
    requester: FocusRequester? = null,
) {
    var focused by remember { mutableStateOf(false) }
    val context = LocalContext.current
    // When its menu closes (a choice or Back), focus comes back to this button rather than being lost.
    val self = remember { androidx.compose.ui.focus.FocusRequester() }
    val wasOpen = remember { booleanArrayOf(false) }
    LaunchedEffect(menuOpen) {
        if (wasOpen[0] && !menuOpen) {
            // The menu (drawn in place) has just gone with the row that had focus: focus comes straight back here, asked
            // again until it has landed (about half a second at most).
            repeat(12) {
                if (focused) {
                    com.snacks.player.tv.ui.DebugFocus.mark(context, label, true)
                    return@LaunchedEffect
                }
                self.requestFocusIfAttached()
                kotlinx.coroutines.delay(40)
            }
        }
        wasOpen[0] = menuOpen
    }
    // While its menu shows, the button (and so its menu) draws over its neighbours in the row.
    Box(Modifier.zIndex(if (menuOpen) 1f else 0f)) {
        val presses = androidx.compose.runtime.remember { androidx.compose.foundation.interaction.MutableInteractionSource() }
        androidx.tv.material3.Surface(
            onClick = onClick,
            interactionSource = presses,
            modifier = Modifier.height(if (text == null) size else size.withText()).then(if (text == null) Modifier.width(size) else Modifier).focusHandle(self).then(if (requester != null) Modifier.focusHandle(requester) else Modifier).pressGuard(presses, onClick).onFocusChanged {
                if (it.isFocused != focused) com.snacks.player.tv.ui.DebugFocus.mark(context, label, it.isFocused)
                if (it.isFocused) com.snacks.player.tv.ui.FocusLook.current = "button"
                focused = it.isFocused
            },
            shape = androidx.tv.material3.ClickableSurfaceDefaults.shape(shape = RoundedCornerShape(50)),
            colors = androidx.tv.material3.ClickableSurfaceDefaults.colors(
                containerColor = Color.Transparent,
                focusedContainerColor = Palette.Platter,
                pressedContainerColor = Palette.Platter,
            ),
            scale = androidx.tv.material3.ClickableSurfaceDefaults.scale(scale = 1f, focusedScale = 1f),
        ) {
            val ink = if (focused) Palette.OnPlatter else Palette.Text
            Row(Modifier.fillMaxHeight().padding(horizontal = if (text != null) 12.dp else 0.dp), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.Center) {
                if (text == null) Spacer(Modifier.weight(1f))
                com.snacks.player.tv.ui.SnacksIcon(icon, ink, iconSize, knockout = if (focused) Palette.Platter else Color.Black)
                if (text != null) {
                    Spacer(Modifier.width(6.dp))
                    CutText(text, style = MaterialTheme.typography.labelLarge, color = ink, maxLines = 1)
                } else {
                    Spacer(Modifier.weight(1f))
                }
            }
        }
        // Its menu, drawn in place above it: the box is the button's size and the panel places itself from it.
        if (menu != null) Box(Modifier.matchParentSize()) { menu() }
    }
}

/** The trickplay thumbnail of the previewed position, above the timeline at that position. */
@Composable
private fun PreviewThumb(base: String?, manifest: TrickplayManifest, previewMs: Long, durationMs: Long) {
    val width = 220.dp
    val height = Dp(width.value * manifest.tileHeight / manifest.tileWidth.coerceAtLeast(1))
    BoxWithConstraints(Modifier.fillMaxWidth().height(height)) {
        val fraction = if (durationMs > 0) (previewMs.toFloat() / durationMs).coerceIn(0f, 1f) else 0f
        // Centred over the scrub point: the track runs between the two 48 dp time labels; clamped at the ends.
        val point = SCRUB_LABEL + (maxWidth - SCRUB_LABEL * 2) * fraction
        val x = (point - width / 2).coerceIn(0.dp, (maxWidth - width).coerceAtLeast(0.dp))
        TrickplayThumb(base, manifest, previewMs, width, Modifier.offset(x = x))
    }
}

/** One tile of a trickplay sheet, cropped by drawing the whole (scaled) sheet behind a tile-sized window. */
@Composable
private fun TrickplayThumb(base: String?, manifest: TrickplayManifest, positionMs: Long, width: Dp, modifier: Modifier = Modifier) {
    val tile = Trickplay.tileAt(manifest, positionMs / 1000.0) ?: return
    val scale = width.value / manifest.tileWidth.coerceAtLeast(1)
    val height = Dp(manifest.tileHeight * scale)
    Box(
        modifier
            .size(width, height)
            .clip(RoundedCornerShape(8.dp))
            .border(2.dp, Palette.Focus, RoundedCornerShape(8.dp))
            .background(Palette.Surface3),
    ) {
        AsyncImage(
            model = base?.let { ServerAddress.resolve(it, tile.sheet) },
            contentDescription = null,
            contentScale = ContentScale.FillBounds,
            modifier = Modifier
                .wrapContentSize(Alignment.TopStart, unbounded = true)
                .offset(x = Dp(-tile.column * manifest.tileWidth * scale), y = Dp(-tile.row * manifest.tileHeight * scale))
                .size(Dp(manifest.columns * manifest.tileWidth * scale), Dp(manifest.rows * manifest.tileHeight * scale)),
        )
    }
}

/**
 * The timeline: focused, Left/Right preview a position (10 s a press, faster held or tapped quickly: playback/Scrub.kt) and
 * Select plays, pauses or jumps there.
 */
@Composable
private fun Scrubber(state: PlayerViewModel.State, previewMs: Long?, focus: FocusRequester, onToggle: () -> Unit, onScrub: (dir: Int, key: android.view.KeyEvent) -> Unit, down: FocusRequester? = null) {
    var focused by remember { mutableStateOf(false) }
    val duration = state.durationMs.coerceAtLeast(1)
    val played = ((previewMs ?: state.positionMs).toFloat() / duration).coerceIn(0f, 1f)
    val buffered = (state.bufferedMs.toFloat() / duration).coerceIn(0f, 1f)
    Box(
        Modifier
            .fillMaxWidth()
            .height(18.dp)
            .focusHandle(focus)
            .onFocusChanged { focused = it.isFocused }
            .focusProperties { if (down != null) this.down = down.orDefault() }
            .onKeyEvent { event ->
                if (event.type != KeyEventType.KeyDown) return@onKeyEvent false
                when (event.key) {
                    Key.DirectionLeft, Key.DirectionRight -> {
                        onScrub(if (event.key == Key.DirectionLeft) -1 else 1, event.nativeKeyEvent)
                        true
                    }
                    // Play or pause once per press: a held Select's repeat is taken and does nothing more.
                    Key.DirectionCenter, Key.Enter -> { if (event.nativeKeyEvent.repeatCount == 0) onToggle(); true }
                    else -> false
                }
            }
            .focusable(),
        contentAlignment = Alignment.CenterStart,
    ) {
        // player.css:485-558: a 6 px track resting at scaleY .667, full when focused; the fill a gradient from accent-deep
        // to accent-strong; a 22 px thumb.
        val height = if (focused) 3.dp else 2.dp
        Box(Modifier.fillMaxWidth().height(height).clip(RoundedCornerShape(50)).background(Color(0x38FFFFFF)))
        Box(Modifier.fillMaxWidth(buffered).height(height).clip(RoundedCornerShape(50)).background(Color(0x40FFFFFF)))
        Box(
            Modifier.fillMaxWidth(played).height(height).clip(RoundedCornerShape(50))
                .background(androidx.compose.ui.graphics.Brush.horizontalGradient(listOf(Palette.AccentDeep, Color(0xFFA593FF)))),
        )
        if (focused) {
            Row(Modifier.fillMaxWidth(played), horizontalArrangement = Arrangement.End) {
                Box(Modifier.size(11.dp).clip(CircleShape).background(Palette.Text))
            }
        }
    }
}


/** 1:02:03 or 12:34. */
fun clock(ms: Long): String {
    val total = (ms / 1000).coerceAtLeast(0)
    val h = total / 3600
    val m = (total % 3600) / 60
    val s = total % 60
    return if (h > 0) String.format(Locale.US, "%d:%02d:%02d", h, m, s) else String.format(Locale.US, "%d:%02d", m, s)
}

/** The time labels either side of the scrubber; the trickplay preview centres on the track between them. */
private val SCRUB_LABEL = 48.dp
