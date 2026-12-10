package com.snacks.player.tv.ui.music.visuals

import kotlin.math.ceil
import kotlin.math.exp
import kotlin.math.floor
import kotlin.math.max
import kotlin.math.min
import kotlin.math.pow

/**
 * The music as the visuals' shaders read it, from one frame's analyser bins (MusicSpectrum: 0..255, as the desktop's
 * getByteFrequencyData) — the desktop engine's analyse(), line for line: [NB] log-spaced spectrum bins (the spectrum texture,
 * and a history row 30 times a second), the bass, mid and high levels eased in, and a beat: a bass jump over its own running
 * average ([beat] decays, [beatAge] counts up, [kick] is that frame's impulse). Pure: unit-tested.
 */
class VisualsAnalysis {
    /** The spectrum texture's row, 0..255 per bin. */
    val spec = ByteArray(NB)
    var bass = 0f; private set
    var mid = 0f; private set
    var high = 0f; private set
    var beat = 0f; private set
    var beatAge = 9f; private set
    var kick = 0f; private set
    /** The history texture's newest row (0 until [HR] - 1). */
    var head = 0; private set
    private var average = 0.2f
    private var lastBeat = -10.0
    private var lastHistory = -10.0

    /** Takes one frame's [bins]; true when a history row is due (write [spec] at row [head]). */
    fun update(bins: IntArray, dt: Float, now: Double): Boolean {
        kick = 0f
        val n = bins.size
        val lo = 1.0
        val hi = n * 0.8
        fun at(i: Int) = lo * (hi / lo).pow(i.toDouble() / (NB - 1))
        for (i in 0 until NB) {
            val a = at(i)
            val b = at(i + 1)
            val value = if (b - a < 1) {
                val k = floor(a).toInt()
                val f = a - k
                bins[k.coerceIn(0, n - 1)] * (1 - f) + bins[min(n - 1, k + 1)] * f
            } else {
                var m = 0
                var k = floor(a).toInt()
                while (k < ceil(b).toInt() && k < n) { m = max(m, bins[k]); k++ }
                m.toDouble()
            }
            spec[i] = value.toInt().coerceIn(0, 255).toByte()
        }
        val b = band(bins, 1, 8)
        val m = band(bins, 8, 90)
        val h = band(bins, 90, 420)
        val ease = 1 - exp(-dt * 12)
        bass += (b - bass) * ease
        mid += (m - mid) * ease
        high += (h - high) * ease
        average += (b - average) * (1 - exp(-dt * 1.5f))
        if (b > average * 1.28f && b > 0.35f && now - lastBeat > 0.28) {
            lastBeat = now
            beat = 1f
            beatAge = 0f
            kick = 0.6f + b
        }
        beat *= exp(-dt * 7)
        beatAge += dt
        if (now - lastHistory > 1.0 / 30) {
            lastHistory = now
            head = (head + 1) % HR
            return true
        }
        return false
    }

    private fun band(bins: IntArray, from: Int, until: Int): Float {
        var sum = 0
        for (i in from until min(until, bins.size)) sum += bins[i]
        return sum / ((until - from) * 255f)
    }

    companion object {
        /** Spectrum bins the shaders read. */
        const val NB = 256

        /** History rows (about two seconds at 30 a second). */
        const val HR = 64
    }
}

/**
 * The four colours the shaders mix, from a cover's pixels (ARGB, row by row from the top): every 97th pixel, weighted by its
 * saturation, in 8 rounds of k-means from four seeds, brightened to a common peak, darkest first, then made linear (the
 * shaders work in linear light) — the desktop engine's palette(), line for line. Pure: unit-tested.
 */
object CoverPalette {
    /** The palette with no cover (the desktop engine's starting one, in linear light). */
    val DEFAULT: Array<FloatArray> = arrayOf(floatArrayOf(.02f, .03f, .2f), floatArrayOf(.4f, .03f, .3f), floatArrayOf(1f, .25f, .08f), floatArrayOf(.05f, .6f, .8f))
        .map { c -> FloatArray(3) { c[it].toDouble().pow(2.2).toFloat() } }.toTypedArray()

    fun of(pixels: IntArray): Array<FloatArray> {
        val samples = ArrayList<FloatArray>()
        var i = 0
        while (i < pixels.size) {
            val p = pixels[i]
            val r = (p shr 16 and 0xFF) / 255f
            val g = (p shr 8 and 0xFF) / 255f
            val b = (p and 0xFF) / 255f
            samples += floatArrayOf(r, g, b, max(r, max(g, b)) - min(r, min(g, b)) + 0.05f)
            i += 97
        }
        if (samples.isEmpty()) return DEFAULT
        var centres = arrayOf(0.0, 0.25, 0.5, 0.75).map { f -> samples[floor(f * (samples.size - 1)).toInt()].copyOf(3) }
        repeat(8) {
            val acc = Array(4) { FloatArray(4) }
            for (p in samples) {
                var best = 0
                var bestD = 9f
                centres.forEachIndexed { index, c ->
                    val d = (c[0] - p[0]).pow(2) + (c[1] - p[1]).pow(2) + (c[2] - p[2]).pow(2)
                    if (d < bestD) { bestD = d; best = index }
                }
                val a = acc[best]
                a[0] += p[0] * p[3]; a[1] += p[1] * p[3]; a[2] += p[2] * p[3]; a[3] += p[3]
            }
            centres = acc.mapIndexed { index, a -> if (a[3] > 0f) floatArrayOf(a[0] / a[3], a[1] / a[3], a[2] / a[3]) else centres[index] }
        }
        return centres.map { c ->
            val peak = max(max(c[0], c[1]), max(c[2], 0.001f))
            val k = min(1.4f, 0.95f / peak)
            FloatArray(3) { min(1f, c[it] * k) }
        }.sortedBy { it[0] + it[1] + it[2] }
            .map { c -> FloatArray(3) { c[it].toDouble().pow(2.2).toFloat() } }
            .toTypedArray()
    }
}

/** Now Playing's visualizer choice (the desktop's music/visuals/model.js). Pure: unit-tested. */
object VisualChoice {
    /** The styles the engine draws, in the menu's order. */
    val STYLES = listOf("fluid", "dust", "silk", "ambient")
    const val OFF = "off"

    /** Whether [choice] shows a visual (a style, not Off). */
    fun shows(choice: String): Boolean = choice in STYLES
}
