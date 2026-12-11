package com.snacks.player.tv.ui.music.visuals

import android.app.ActivityManager
import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.RadialGradient
import android.graphics.Shader
import android.graphics.drawable.BitmapDrawable
import android.os.Handler
import android.os.Looper
import android.util.Log
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.compose.ui.viewinterop.AndroidView
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import coil.imageLoader
import coil.request.ImageRequest
import coil.request.SuccessResult
import com.snacks.player.tv.api.ArtworkColors
import com.snacks.player.tv.playback.MusicTap

/** Whether this TV can draw the visuals: OpenGL ES 3.0 (Robolectric reports none, so its tests keep the blurred cover). */
fun visualsSupported(context: Context): Boolean {
    val manager = context.getSystemService(Context.ACTIVITY_SERVICE) as? ActivityManager ?: return false
    return manager.deviceConfigurationInfo.reqGlEsVersion >= 0x30000
}

/**
 * Now Playing's visuals: [style] drawn by [VisualsRenderer] into a [VisualsSurface] of 640×360 scaled to the screen,
 * part of the app's window (what is drawn over it in Compose shows on top). The tap runs while this is shown
 * and the app is in front. The cover is [coverUrl] once it has loaded (the last one stays until then); without one, or when
 * it fails, a gradient in [colors] (the desktop's placeholderCover). [onDrawn] (main thread) once the surface has its first
 * frame; [onFailure] when this GPU can't.
 */
@Composable
fun MusicVisuals(
    tap: MusicTap,
    style: String,
    coverUrl: String?,
    colors: ArtworkColors?,
    onDrawn: () -> Unit,
    onFailure: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val context = LocalContext.current
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    val drawn by rememberUpdatedState(onDrawn)
    val failure by rememberUpdatedState(onFailure)
    val renderer = remember {
        val main = Handler(Looper.getMainLooper())
        VisualsRenderer(tap, style, onDrawn = { main.post { drawn() } }, onFailure = { main.post { failure() } })
    }
    SideEffect { renderer.style = style }
    val view = remember {
        val main = Handler(Looper.getMainLooper())
        VisualsSurface(context, renderer, SURFACE_W, SURFACE_H, onFailure = { reason ->
            Log.w("SnacksVisuals", "Visuals unavailable: $reason")
            main.post { failure() }
        })
    }
    DisposableEffect(lifecycle, view) {
        val observer = LifecycleEventObserver { _, event ->
            when (event) {
                Lifecycle.Event.ON_RESUME -> { tap.active = true; view.resume() }
                Lifecycle.Event.ON_PAUSE -> { tap.active = false; view.pause() }
                else -> Unit
            }
        }
        lifecycle.addObserver(observer)
        onDispose {
            lifecycle.removeObserver(observer)
            tap.active = false
        }
    }
    LaunchedEffect(coverUrl, colors) {
        val loaded = coverUrl?.let { url ->
            val request = ImageRequest.Builder(context).data(url).size(COVER_PX).allowHardware(false).build()
            ((context.imageLoader.execute(request) as? SuccessResult)?.drawable as? BitmapDrawable)?.bitmap
        }
        renderer.setCover(loaded ?: placeholderCover(colors))
    }
    AndroidView(factory = { view }, modifier = modifier)
}

/**
 * The visuals' size, scaled to the screen: what the owner's TV (Mali-G52) draws at 60 fps with the controls at theirs; the
 * pictures are soft (fluid, light, bloom) and keep their look scaled up.
 */
private const val SURFACE_W = 640
private const val SURFACE_H = 360
private const val COVER_PX = 512
private val HEX = Regex("^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6})$")

/** The album's colours from corner to corner with a soft light at the top right (the desktop's placeholderCover). */
internal fun placeholderCover(colors: ArtworkColors?): Bitmap {
    val bitmap = Bitmap.createBitmap(256, 256, Bitmap.Config.ARGB_8888)
    val canvas = Canvas(bitmap)
    val from = color(colors?.background, "#20263a")
    val to = color(colors?.accent, "#6a2bd9")
    canvas.drawRect(0f, 0f, 256f, 256f, Paint().apply { shader = LinearGradient(0f, 0f, 256f, 256f, from, to, Shader.TileMode.CLAMP) })
    val glow = RadialGradient(170f, 90f, 210f, 0x59FFFFFF, 0x00FFFFFF, Shader.TileMode.CLAMP)
    canvas.drawRect(0f, 0f, 256f, 256f, Paint().apply { shader = glow })
    return bitmap
}

/** A `#rgb` / `#rrggbb` colour as ARGB, else [fallback] (the desktop's safeColor). */
internal fun color(value: String?, fallback: String): Int {
    val hex = value?.takeIf { HEX.matches(it) } ?: fallback
    val digits = hex.drop(1).let { if (it.length == 3) it.map { c -> "$c$c" }.joinToString("") else it }
    return (0xFF000000 or digits.toLong(16)).toInt()
}
