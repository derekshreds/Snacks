package com.snacks.player.tv

import androidx.media3.common.C
import com.snacks.player.tv.playback.MusicSpectrum
import com.snacks.player.tv.playback.MusicTap
import com.snacks.player.tv.ui.music.visuals.CoverPalette
import com.snacks.player.tv.ui.music.visuals.VisualChoice
import com.snacks.player.tv.ui.music.visuals.VisualsAnalysis
import com.snacks.player.tv.ui.music.visuals.VisualsShaders
import com.snacks.player.tv.ui.music.visuals.color
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.shadows.ShadowSystemClock
import java.io.File
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.time.Duration
import kotlin.math.PI
import kotlin.math.roundToInt
import kotlin.math.sin

/**
 * Now Playing's visuals on the TV: the music player's sound as the visuals take it (MusicTap), analysed as the desktop's Web
 * Audio analyser does (MusicSpectrum), read as the desktop engine reads it (VisualsAnalysis, CoverPalette), and drawn by the
 * desktop engine's own shaders.
 */
@RunWith(RobolectricTestRunner::class)
class MusicVisualsTest {

    private fun sine(hz: Double, rate: Int, n: Int, amplitude: Double = 0.5, from: Int = 0) =
        FloatArray(n) { (amplitude * sin(2 * PI * hz * (from + it) / rate)).toFloat() }

    /* ---------- The spectrum ---------- */

    @Test
    fun aToneLightsItsOwnBinAndSilenceLightsNone() {
        val spectrum = MusicSpectrum()
        val bin = (1000.0 * spectrum.size / 44_100).roundToInt()
        repeat(12) { spectrum.analyse(sine(1000.0, 44_100, spectrum.size)) }
        val peak = spectrum.bytes.indices.maxByOrNull { spectrum.bytes[it] }!!
        assertEquals("1 kHz peaks at its bin", bin.toDouble(), peak.toDouble(), 1.0)
        assertTrue("loud there (${spectrum.bytes[peak]})", spectrum.bytes[peak] > 200)
        assertTrue("quiet far from it", spectrum.bytes[bin * 4] < spectrum.bytes[peak] / 3)
        val quiet = MusicSpectrum()
        quiet.analyse(FloatArray(quiet.size))
        assertTrue("silence: every bin 0", quiet.bytes.all { it == 0 })
    }

    @Test
    fun theSpectrumEasesAsTheDesktopsAnalyserDoes() {
        val spectrum = MusicSpectrum()
        val bin = (1000.0 * spectrum.size / 44_100).roundToInt()
        // A soft tone (its level inside the analyser's -100..-30 dB).
        spectrum.analyse(sine(1000.0, 44_100, spectrum.size, amplitude = 0.01))
        val first = spectrum.bytes[bin]
        repeat(12) { spectrum.analyse(sine(1000.0, 44_100, spectrum.size, amplitude = 0.01)) }
        val held = spectrum.bytes[bin]
        assertTrue("it rises over frames ($first, then $held)", held > first)
        spectrum.analyse(FloatArray(spectrum.size))
        val after = spectrum.bytes[bin]
        assertTrue("silence after it: down, not gone at once ($held, then $after)", after in 1 until held)
    }

    /* ---------- The tap ---------- */

    private fun pcm16(vararg frames: Pair<Short, Short>): ByteBuffer {
        val buffer = ByteBuffer.allocate(frames.size * 4).order(ByteOrder.nativeOrder())
        for ((l, r) in frames) buffer.putShort(l).putShort(r)
        buffer.flip()
        return buffer
    }

    @Test
    fun theTapKeepsTheSoundOnlyWhileAVisualShows() {
        val tap = MusicTap()
        tap.flush(48_000, 2, C.ENCODING_PCM_16BIT)
        val out = FloatArray(2)
        tap.handleBuffer(pcm16(16384.toShort() to 16384.toShort(), 16384.toShort() to 16384.toShort()))
        assertFalse("nothing kept with no visual showing", tap.latest(out, 0))
        tap.active = true
        // Left and right mixed to one.
        tap.handleBuffer(pcm16(16384.toShort() to 0.toShort(), (-16384).toShort() to (-16384).toShort(), 8192.toShort() to 24576.toShort()))
        assertTrue(tap.latest(out, 0))
        assertArrayEquals("the newest two, mixed to mono", floatArrayOf(-0.5f, 0.5f), out, 1e-4f)
        assertTrue(tap.latest(out, 1))
        assertArrayEquals("one frame behind", floatArrayOf(0.25f, -0.5f), out, 1e-4f)
        assertEquals(48_000, tap.sampleRate)
    }

    @Test
    fun theTapTakesFloatSoundAndGoesQuietWhenItStops() {
        val tap = MusicTap().apply { active = true }
        tap.flush(44_100, 1, C.ENCODING_PCM_FLOAT)
        val buffer = ByteBuffer.allocate(16).order(ByteOrder.nativeOrder())
        floatArrayOf(0.1f, 0.2f, 0.3f, 0.4f).forEach { buffer.putFloat(it) }
        buffer.flip()
        tap.handleBuffer(buffer)
        val out = FloatArray(3)
        assertTrue(tap.latest(out, 0))
        assertArrayEquals(floatArrayOf(0.2f, 0.3f, 0.4f), out, 1e-6f)
        // Paused (no buffers for a while): silence, as the desktop's analyser gives when the music stops.
        ShadowSystemClock.advanceBy(Duration.ofMillis(600))
        assertFalse(tap.latest(out, 0))
        assertArrayEquals(FloatArray(3), out, 0f)
    }

    /**
     * The visuals analyse what is heard: the tap knows the media time of its newest sample (the sink's buffer times) and the
     * time being heard (the sink's position, which the player's lip sync goes by), and reads that far back, a little sooner
     * for the picture's way to the screen; before it knows, a fixed guess; a seek starts it again.
     */
    @Test
    fun theVisualsReadTheSoundBeingHeardByTheMusicsOwnClock() {
        val tap = MusicTap().apply { active = true }
        tap.flush(48_000, 1, C.ENCODING_PCM_16BIT)
        val guess = tap.delayFrames()
        assertEquals("before the clock: about a sink's buffer and a TV's output", 14_400, guess)
        // A second of sound from 10 s into the song while 10.6 s is being heard.
        tap.presenting(10_000_000L)
        tap.handleBuffer(ByteBuffer.allocate(48_000 * 2).order(ByteOrder.nativeOrder()))
        tap.heard(10_600_000L)
        // The newest sample is at 11 s: what is heard (10.6 s, 60 ms sooner) is 0.34 s behind it.
        assertEquals(16_320, tap.delayFrames())
        // 100 ms on, nothing written: what is heard has moved on, 100 ms nearer the newest.
        ShadowSystemClock.advanceBy(Duration.ofMillis(100))
        assertEquals(11_520, tap.delayFrames())
        // The next buffer carries on from the last one's end.
        tap.handleBuffer(ByteBuffer.allocate(4_800 * 2).order(ByteOrder.nativeOrder()))
        assertEquals(16_320, tap.delayFrames())
        tap.flush(48_000, 1, C.ENCODING_PCM_16BIT)
        assertEquals("a seek: the guess until the clock is known again", guess, tap.delayFrames())
    }

    /* ---------- The engine's reading of the music and the cover ---------- */

    @Test
    fun aBassJumpIsABeatAndTheHistoryMovesAboutThirtyTimesASecond() {
        val analysis = VisualsAnalysis()
        val quiet = IntArray(1024) { 20 }
        var rows = 0
        var now = 0.0
        repeat(58) {
            now += 1.0 / 58
            if (analysis.update(quiet, 1f / 58, now)) rows++
        }
        assertEquals("a second of frames: a history row every other one", 29, rows)
        assertEquals("no beat in a steady quiet", 0f, analysis.kick)
        val loud = IntArray(1024) { if (it < 8) 240 else 20 }
        now += 1.0 / 58
        analysis.update(loud, 1f / 58, now)
        assertTrue("the bass jump kicks (${analysis.kick})", analysis.kick > 0.6f)
        assertEquals("a fresh beat", 0f, analysis.beatAge, 0.02f)
        now += 1.0 / 58
        analysis.update(loud, 1f / 58, now)
        assertEquals("one kick a beat", 0f, analysis.kick)
        assertTrue("the bass level follows (${analysis.bass})", analysis.bass > 0.05f)
        assertTrue("the spectrum row shows the low end", (analysis.spec[0].toInt() and 0xFF) > 200)
    }

    @Test
    fun theCoversColoursAreItsOwnDarkestFirstInLinearLight() {
        // A cover half deep blue, half bright orange.
        val pixels = IntArray(512 * 512) { if (it < 512 * 256) 0xFF102080.toInt() else 0xFFFF8020.toInt() }
        val palette = CoverPalette.of(pixels)
        assertEquals(4, palette.size)
        val brightness = palette.map { it.sum() }
        assertEquals("darkest first", brightness.sorted(), brightness)
        val brightest = palette.last()
        assertTrue("the orange, brightened (${brightest.toList()})", brightest[0] > 0.8f && brightest[0] > brightest[2] * 4)
        val darkest = palette.first()
        assertTrue("the blue (${darkest.toList()})", darkest[2] > darkest[0])
        assertTrue("no cover: the engine's own colours", CoverPalette.of(IntArray(0)) === CoverPalette.DEFAULT)
    }

    @Test
    fun aCoverlessSongsColoursAreTheAlbumsOrTheDesktopsDefaults() {
        assertEquals(0xFFAABBCC.toInt(), color("#abc", "#000000"))
        assertEquals(0xFF20263A.toInt(), color("#20263a", "#000000"))
        assertEquals("not a colour: the default", 0xFF6A2BD9.toInt(), color("purple", "#6a2bd9"))
        assertEquals("none: the default", 0xFF20263A.toInt(), color(null, "#20263a"))
    }

    @Test
    fun theStylesAreTheDesktopsWithOff() {
        assertEquals(listOf("fluid", "dust", "silk", "ambient"), VisualChoice.STYLES)
        assertTrue(VisualChoice.STYLES.all(VisualChoice::shows))
        assertFalse(VisualChoice.shows(VisualChoice.OFF))
        assertFalse(VisualChoice.shows("lava"))
    }

    /* ---------- One set of shaders ---------- */

    /** The desktop engine, from the module's folder (players/android/app) or above it. */
    private fun desktopEngine(): String {
        var dir: File? = File("").absoluteFile
        while (dir != null) {
            val engine = File(dir, "players/desktop/renderer/js/music/visuals/engine.js")
            if (engine.isFile) return engine.readText()
            val sibling = File(dir, "desktop/renderer/js/music/visuals/engine.js")
            if (sibling.isFile) return sibling.readText()
            dir = dir.parentFile
        }
        error("the desktop engine (players/desktop/renderer/js/music/visuals/engine.js) not found")
    }

    /** VisualsShaders is the desktop's shaders as they are (players/android/scripts/sync-visual-shaders.py writes it). */
    @Test
    fun theTvDrawsWithTheDesktopsShaders() {
        val engine = desktopEngine()
        val named = Regex("const (V2|F2|DUST_UPDATE|DUST_DRAW_V|DUST_DRAW_F|SILK_V|SILK_F)=`([^`]*)`").findAll(engine)
            .associate { it.groupValues[1] to it.groupValues[2] }
        val ours = mapOf(
            "V2" to VisualsShaders.V2, "F2" to VisualsShaders.F2, "DUST_UPDATE" to VisualsShaders.DUST_UPDATE,
            "DUST_DRAW_V" to VisualsShaders.DUST_DRAW_V, "DUST_DRAW_F" to VisualsShaders.DUST_DRAW_F,
            "SILK_V" to VisualsShaders.SILK_V, "SILK_F" to VisualsShaders.SILK_F,
        )
        val stale = "run players/android/scripts/sync-visual-shaders.py"
        for ((name, source) in ours) assertEquals("$name: $stale", named[name], source)
        val start = engine.indexOf("const SRC={")
        val block = engine.substring(start, engine.indexOf("\n};", start))
        val passes = Regex("\n(\\w+):`([^`]*)`").findAll(block).map { it.groupValues[1] to it.groupValues[2] }.toList()
        assertEquals("the passes, in order: $stale", passes.map { it.first }, VisualsShaders.PASSES.keys.toList())
        for ((name, source) in passes) assertEquals("$name: $stale", source, VisualsShaders.PASSES[name])
        assertEquals("the particles' feedback: $stale", Regex("prog\\(DUST_UPDATE,`([^`]*)`").find(engine)?.groupValues?.get(1), VisualsShaders.FEEDBACK_F)
    }

    /**
     * The TV's composite for Cover dust, Silk and Ambient (TvShaders) is the desktop's with the page's scrim over it and the
     * bloom's first two levels read: built from the desktop's text, so a change to that text has to keep its ending.
     */
    @Test
    fun theTvsCompositeIsTheDesktopsWithTheScrim() {
        val desktop = VisualsShaders.PASSES.getValue("composite")
        val tv = com.snacks.player.tv.ui.music.visuals.TvShaders.COMPOSITE_SCRIM
        assertTrue("the desktop's tone mapping kept", tv.contains("vec3 aces(vec3 x)") && desktop.contains("vec3 aces(vec3 x)"))
        assertTrue("the scrim over the grain", tv.endsWith("o=vec4(scrim(c+(g-.5)*.03),1.);}"))
        assertTrue("both bloom levels", tv.contains("texture(uBloom,vUv).rgb+texture(uBloom2,vUv).rgb"))
        assertTrue("the fluid's picture has the scrim too", com.snacks.player.tv.ui.music.visuals.TvShaders.FLUID_COMPOSITE.contains("scrim("))
    }
}
