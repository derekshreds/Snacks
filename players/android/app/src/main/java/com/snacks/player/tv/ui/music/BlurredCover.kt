package com.snacks.player.tv.ui.music

import android.graphics.Bitmap
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ColorFilter
import androidx.compose.ui.graphics.ColorMatrix
import androidx.compose.ui.graphics.FilterQuality
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.foundation.background
import coil.compose.AsyncImage
import coil.request.ImageRequest
import coil.size.Size
import coil.transform.Transformation

/**
 * The music pages' backdrop (music.css:317-346, :585-610): the cover blurred (64–90 px), saturated 1.5–1.7 and dimmed to
 * .62, under the page's scrims. Fire OS 7 (Android 9) has no RenderEffect, so the cover is decoded small, softened with a
 * box blur and scaled up: the same wash of its colours at a fraction of the work. [underneath] (Now Playing's visuals) is drawn
 * under the image, at [imageAlpha], and the scrims, which it keeps without a cover.
 */
@Composable
fun BlurredCover(
    url: String?,
    saturation: Float = 1.5f,
    brightness: Float = 0.62f,
    modifier: Modifier = Modifier,
    imageAlpha: () -> Float = { 1f },
    underneath: (@Composable () -> Unit)? = null,
) {
    if (url == null && underneath == null) return
    val context = LocalContext.current
    val request = remember(url) {
        url?.let { ImageRequest.Builder(context).data(it).size(Size(48, 48)).transformations(SoftBlur).memoryCacheKey("blur:$it").build() }
    }
    val filter = remember(saturation, brightness) {
        val matrix = ColorMatrix().apply { setToSaturation(saturation) }
        val dim = ColorMatrix(floatArrayOf(brightness, 0f, 0f, 0f, 0f, 0f, brightness, 0f, 0f, 0f, 0f, 0f, brightness, 0f, 0f, 0f, 0f, 0f, 1f, 0f))
        matrix.timesAssign(dim)
        ColorFilter.colorMatrix(matrix)
    }
    Box(modifier.fillMaxSize()) {
        // Now Playing's visuals go under the image, which fades to show them.
        underneath?.invoke()
        if (request != null) AsyncImage(
            model = request,
            contentDescription = null,
            contentScale = ContentScale.Crop,
            colorFilter = filter,
            filterQuality = FilterQuality.High,
            modifier = if (underneath == null) Modifier.fillMaxSize() else Modifier.fillMaxSize().graphicsLayer { alpha = imageAlpha() },
        )
        // The scrims: the canvas rising from the foot and a soft dark field under the text.
        // (Over Now Playing's visuals they draw it themselves, TvShaders: it fades with the image.)
        val scrim = if (underneath == null) Modifier.fillMaxSize() else Modifier.fillMaxSize().graphicsLayer { alpha = imageAlpha() }
        Box(scrim.background(Brush.verticalGradient(0f to Color(0x6607080C), 0.55f to Color(0x8C07080C), 1f to Color(0xF207080C))))
    }
}

/** A three-pass box blur (radius 3) on the small decoded cover. */
private object SoftBlur : Transformation {
    override val cacheKey: String = "soft-blur-3x3"

    override suspend fun transform(input: Bitmap, size: Size): Bitmap {
        val w = input.width
        val h = input.height
        val pixels = IntArray(w * h)
        input.copy(Bitmap.Config.ARGB_8888, false).getPixels(pixels, 0, w, 0, 0, w, h)
        val buffer = IntArray(w * h)
        repeat(3) {
            pass(pixels, buffer, w, h, horizontal = true)
            pass(buffer, pixels, w, h, horizontal = false)
        }
        return Bitmap.createBitmap(pixels, w, h, Bitmap.Config.ARGB_8888)
    }

    private fun pass(src: IntArray, dst: IntArray, w: Int, h: Int, horizontal: Boolean) {
        val radius = 3
        val lines = if (horizontal) h else w
        val length = if (horizontal) w else h
        for (line in 0 until lines) {
            for (i in 0 until length) {
                var r = 0
                var g = 0
                var b = 0
                var n = 0
                for (k in -radius..radius) {
                    val j = (i + k).coerceIn(0, length - 1)
                    val p = if (horizontal) src[line * w + j] else src[j * w + line]
                    r += (p shr 16) and 0xFF
                    g += (p shr 8) and 0xFF
                    b += p and 0xFF
                    n++
                }
                val out = (0xFF shl 24) or ((r / n) shl 16) or ((g / n) shl 8) or (b / n)
                if (horizontal) dst[line * w + i] = out else dst[i * w + line] = out
            }
        }
    }
}
