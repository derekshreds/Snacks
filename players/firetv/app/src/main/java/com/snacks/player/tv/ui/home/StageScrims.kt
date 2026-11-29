package com.snacks.player.tv.ui.home

import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Shader
import coil.size.Size
import coil.transform.Transformation

/**
 * The Home stage's three scrims over its picture (home.css): the floor rising from the foot, the deep tone across the text
 * column, and the night along the top under the bar. Each is (fraction along its axis, alpha) stops of one colour. They
 * are drawn live over the field when a title has no picture, and baked into the picture once per title otherwise
 * ([StageBake]), so a frame of the stage draws one bitmap instead of the picture and three full-screen gradients.
 */
internal object StageScrims {
    /** Vertical, top to bottom, in the floor colour. */
    val FLOOR = listOf(0f to 0f, 0.35f to 0f, 0.38f to 0.03f, 0.41f to 0.08f, 0.45f to 0.17f, 0.50f to 0.29f, 0.56f to 0.45f, 0.62f to 0.62f, 0.68f to 0.78f, 0.74f to 0.90f, 0.80f to 0.97f, 1f to 1f)

    /** Horizontal, left to right, in the deep colour. */
    val DEEP = listOf(0f to 0.95f, 0.36f to 0.90f, 0.53f to 0.87f, 0.58f to 0.72f, 0.63f to 0.52f, 0.68f to 0.33f, 0.73f to 0.18f, 0.78f to 0.07f, 0.85f to 0f)

    /** Vertical, top to bottom, in the night (#05060A). */
    val NIGHT = listOf(0f to 0.62f, 0.06f to 0.42f, 0.11f to 0.22f, 0.16f to 0.09f, 0.20f to 0.02f, 0.23f to 0f)
    const val NIGHT_COLOR = 0xFF05060AL
}

/**
 * Bakes the stage scrims for a title's [tones] into its picture, on Coil's worker thread, once per picture (the result is
 * what the memory cache keeps). The picture keeps its size; the scrims are fractions of it, as on the screen, where the
 * 16:9 picture fills the stage.
 */
internal class StageBake(private val deep: Long, private val floor: Long) : Transformation {
    override val cacheKey: String = "stage-scrims-v1-${deep.toString(16)}-${floor.toString(16)}"

    override suspend fun transform(input: Bitmap, size: Size): Bitmap {
        val baking = com.snacks.player.tv.HeroLog.now()
        val out = if (input.config == Bitmap.Config.ARGB_8888 && input.isMutable) input else input.copy(Bitmap.Config.ARGB_8888, true)
        val canvas = Canvas(out)
        val w = out.width.toFloat()
        val h = out.height.toFloat()
        val paint = Paint(Paint.ANTI_ALIAS_FLAG or Paint.DITHER_FLAG)
        fun draw(stops: List<Pair<Float, Float>>, color: Long, x1: Float, y1: Float) {
            val rgb = (color and 0xFFFFFF).toInt()
            val colors = IntArray(stops.size) { ((stops[it].second.coerceIn(0f, 1f) * 255).toInt() shl 24) or rgb }
            val positions = FloatArray(stops.size) { stops[it].first }
            paint.shader = LinearGradient(0f, 0f, x1, y1, colors, positions, Shader.TileMode.CLAMP)
            canvas.drawRect(0f, 0f, w, h, paint)
        }
        draw(StageScrims.FLOOR, floor, 0f, h)
        draw(StageScrims.DEEP, deep, w, 0f)
        draw(StageScrims.NIGHT, StageScrims.NIGHT_COLOR, 0f, h)
        com.snacks.player.tv.HeroLog.span("bake", "${out.width}x${out.height} ${input.config}", baking)
        // Hand the finished picture to the GPU now, from this worker, instead of in the frame that first shows it (on the
        // TV the slow sideways frames spent ~30 ms in the sync step, where such an upload otherwise lands).
        // (Timing builds, `artopaque`:) marked opaque, so it is drawn without blending; it has no transparent pixel.
        if (com.snacks.player.tv.PerfSwitches.artOpaque) out.setHasAlpha(false)
        // (Timing builds, `hwpicture`:) handed to the GPU once, now, as a hardware bitmap (the same pixels), so no later
        // first draw has to upload it again.
        if (com.snacks.player.tv.PerfSwitches.hwPicture && android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.O) {
            val copying = com.snacks.player.tv.HeroLog.now()
            val hardware = out.copy(Bitmap.Config.HARDWARE, false)
            com.snacks.player.tv.HeroLog.span("hwcopy-bake", "${out.width}x${out.height}", copying)
            hardware?.let { return it }
        }
        out.prepareToDraw()
        return out
    }
}
