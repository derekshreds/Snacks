package com.snacks.player.tv.ui.home

import android.graphics.Matrix
import android.view.TextureView
import androidx.annotation.OptIn
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.tween
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.State
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.viewinterop.AndroidView
import androidx.media3.common.AudioAttributes
import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.VideoSize
import androidx.media3.common.util.UnstableApi
import com.snacks.player.tv.AppGraph
import com.snacks.player.tv.playback.PlayerFactory
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.filterNotNull
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.async
import kotlinx.coroutines.selects.select
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull

/**
 * The stage's preview (the desktop's Home preview, opt-in on the TV: Settings › Interface › Previews on Home, off by
 * default). Resting on a title with a server-made clip (`previewUrl`), after [StagePreviews.DWELL_MS] (Home's first title:
 * [StagePreviews.LANDING_MS]) the clip plays silent over the stage's picture, under the stage's own scrims, and fades in
 * once its first frame is drawn (600 ms). Any key fades it out (160 ms); at its end it fades back to the picture (600 ms).
 * One clip per title per Home visit; none for a title part-watched (its progress shows on the stage) or with Reduce motion.
 * One player at a time, video only, no audio focus (the music playing keeps playing), released as soon as the clip stops.
 */
@OptIn(UnstableApi::class)
@Composable
internal fun StagePreview(graph: AppGraph, heroState: State<HeroModel?>) {
    val settings by graph.settings.collectAsState()
    if (!settings.homePreviews || settings.reduceMotion) return
    val context = LocalContext.current
    val hero = heroState.value
    val item = hero?.item
    val url = item?.previewUrl?.takeIf { hero.progress == null && StagePreviews.PATH.matches(it) }
    val alpha = remember { Animatable(0f) }
    val active = remember { mutableStateOf(false) }
    val surface = remember { mutableStateOf<TextureView?>(null) }
    LaunchedEffect(item?.id, url) {
        if (item == null || url == null || item.id in StagePreviews.played) return@LaunchedEffect
        val landing = StagePreviews.firstTitle
        StagePreviews.firstTitle = false
        delay(if (landing) StagePreviews.LANDING_MS else StagePreviews.DWELL_MS)
        val base = graph.auth.serverBase ?: return@LaunchedEffect
        active.value = true
        var made: androidx.media3.exoplayer.ExoPlayer? = null
        try {
            val view = snapshotFlow { surface.value }.filterNotNull().first()
            val player = PlayerFactory.create(context, base, graph.auth::currentAccessToken).also { made = it }
            // Silent and video only: no audio focus (the music keeps playing), no audio decoded at all.
            player.setAudioAttributes(AudioAttributes.DEFAULT, false)
            player.volume = 0f
            player.trackSelectionParameters = player.trackSelectionParameters.buildUpon().setTrackTypeDisabled(C.TRACK_TYPE_AUDIO, true).build()
            player.repeatMode = Player.REPEAT_MODE_OFF
            val firstFrame = CompletableDeferred<Unit>()
            val ended = CompletableDeferred<Unit>()
            player.addListener(object : Player.Listener {
                override fun onRenderedFirstFrame() {
                    firstFrame.complete(Unit)
                }

                override fun onPlaybackStateChanged(state: Int) {
                    if (state == Player.STATE_ENDED) ended.complete(Unit)
                }

                override fun onPlayerError(error: PlaybackException) {
                    ended.complete(Unit)
                    firstFrame.cancel()
                }

                override fun onVideoSizeChanged(size: VideoSize) {
                    cover(view, size)
                }
            })
            player.setVideoTextureView(view)
            player.setMediaItem(MediaItem.fromUri(base.trimEnd('/') + url))
            player.prepare()
            player.playWhenReady = true
            // A clip that does not draw in time (a slow link, an error) is let go quietly: the picture stays.
            val drew = withTimeoutOrNull(StagePreviews.START_LIMIT_MS) { runCatching { firstFrame.await() }.isSuccess } == true
            if (!drew) return@LaunchedEffect
            StagePreviews.played += item.id
            alpha.animateTo(1f, tween(600, easing = com.snacks.player.tv.ui.EaseOut))
            val key = async { StagePreviews.keys.first() }
            val byKey = select {
                ended.onAwait { false }
                key.onAwait { true }
            }
            key.cancel()
            alpha.animateTo(0f, tween(if (byKey) 160 else 600, easing = com.snacks.player.tv.ui.EaseOut))
        } finally {
            withContext(NonCancellable) {
                alpha.snapTo(0f)
                made?.release()
                active.value = false
            }
        }
    }
    if (!active.value) return
    // The clip covers the stage as its picture does, under the stage's scrims (the stage's words stay legible).
    val tones = remember(item?.id) { hero?.tones ?: StageTones.BRAND }
    Box(Modifier.fillMaxSize().testTag("stage-preview").graphicsLayer { this.alpha = alpha.value }) {
        AndroidView(
            factory = { TextureView(it).also { view -> surface.value = view } },
            modifier = Modifier.fillMaxSize(),
            onRelease = { surface.value = null },
        )
        Box(Modifier.fillMaxSize().drawBehind { drawStageScrims(Color(tones.floor), Color(tones.deep)) })
    }
}

/** A clip of another shape than the stage's: cropped to cover it, centred (a TextureView stretches by default). */
private fun cover(view: TextureView, size: VideoSize) {
    val w = view.width.toFloat()
    val h = view.height.toFloat()
    if (w <= 0f || h <= 0f || size.width <= 0 || size.height <= 0) return
    val video = size.width * size.pixelWidthHeightRatio / size.height
    val box = w / h
    val matrix = Matrix()
    if (video > box) matrix.setScale(video / box, 1f, w / 2, h / 2) else matrix.setScale(1f, box / video, w / 2, h / 2)
    view.setTransform(matrix)
}

/** The previews' rules and what Home has played this visit. */
internal object StagePreviews {
    /** The server's clips (the desktop's stage.js PREVIEW_PATH). */
    val PATH = Regex("^/api/media/v1/previews/[A-Za-z0-9_-]{16,128}\\.mp4$")

    /** Rest on a title this long before its clip (the desktop's TV timings, intent-clock.js). */
    const val DWELL_MS = 3_000L

    /** Home's first title waits longer. */
    const val LANDING_MS = 4_500L

    /** A clip that has drawn nothing by then is let go. */
    const val START_LIMIT_MS = 8_000L

    /** Titles whose clip played this Home visit. */
    val played = HashSet<Int>()

    /** The next title is Home's first (set again when Home is shown). */
    var firstTitle = true

    /** Home's key presses (any key stops a clip). */
    val keys = MutableSharedFlow<Unit>(extraBufferCapacity = 1)

    /** Home shown anew: every title may play again, the first one waits [LANDING_MS]. */
    fun newVisit() {
        played.clear()
        firstTitle = true
    }
}
