package com.snacks.player.tv.ui.music.visuals

import android.graphics.Bitmap
import android.opengl.GLES30
import android.opengl.GLSurfaceView
import android.opengl.Matrix
import android.os.SystemClock
import android.util.Log
import com.snacks.player.tv.playback.MusicSpectrum
import com.snacks.player.tv.playback.MusicTap
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.FloatBuffer
import java.nio.ShortBuffer
import javax.microedition.khronos.egl.EGLConfig
import javax.microedition.khronos.opengles.GL10
import kotlin.math.cos
import kotlin.math.min
import kotlin.math.roundToInt
import kotlin.math.sin
import kotlin.random.Random

/**
 * Now Playing's visuals on the TV (GLES 3.0): the desktop engine's styles (players/desktop/renderer/js/music/visuals/engine.js)
 * with its shaders (VisualsShaders) — Fluid, Cover dust, Silk and Ambient cover drawn in HDR, then bloom, filmic tone mapping,
 * vignette and grain — made for a TV's GPU, which is bound by texture reads (TvShaders): 640×360 scaled to the screen, each
 * texture as few bytes as it needs, the bloom a dual Kawase chain, the fluid lit where its picture is made, its step (the
 * desktop's 128-row grid and twenty solver steps) spread over two frames at the music's time, and the page's scrim drawn here.
 * The music's PCM comes from [tap] (the music player's TeeAudioProcessor), analysed as the desktop's Web Audio analyser does
 * (MusicSpectrum, VisualsAnalysis). Cover dust draws a quarter of the desktop's particles at twice their size. [onFailure]
 * (any thread) when this GPU can't: no GLES 3.0 half-float render targets, a shader the driver refuses; Now Playing then
 * keeps its blurred cover. [onDrawn] (GL thread) once a surface has its first frame.
 */
class VisualsRenderer(
    private val tap: MusicTap,
    style: String,
    private val onDrawn: () -> Unit,
    private val onFailure: (String) -> Unit,
) : GLSurfaceView.Renderer {

    @Volatile var style: String = style

    @Volatile private var pendingCover: Bitmap? = null
    @Volatile private var coverChanged = false

    /** A new cover (null: the neutral one), uploaded on the GL thread at the next frame. */
    fun setCover(bitmap: Bitmap?) {
        pendingCover = bitmap
        coverChanged = true
    }

    private var failed = false
    private var drawn = false
    // The screen's buffer as it is this frame (VisualsSurface): the last pass draws to all of it.
    private var screenW = 0
    private var screenH = 0

    /** The size of the buffer this frame goes to (GL thread, before [onDrawFrame]). */
    fun screen(width: Int, height: Int) {
        screenW = width
        screenH = height
    }
    private var packedFloat = true
    private var w = 0
    private var h = 0
    private val start = SystemClock.elapsedRealtimeNanos()
    private var previous = 0.0
    private val spectrum = MusicSpectrum()
    private val window = FloatArray(spectrum.size)
    private val analysis = VisualsAnalysis()
    private var palette = CoverPalette.DEFAULT
    private val random = Random(7)
    private var frames = 0
    private var fpsAt = 0.0

    // ---- GL objects ----
    private val programs = HashMap<String, Program>()
    private var quadVao = 0
    // The spectrum and its history in two copies each, written in turn: never a texture a frame still in flight reads
    // (Mali drivers wait for that frame, or copy the texture).
    private val specTexs = IntArray(2)
    private val histTexs = IntArray(2)
    private var copy = 0
    private val specTex get() = specTexs[copy]
    private val histTex get() = histTexs[copy]
    private val history: ByteBuffer = ByteBuffer.allocateDirect(VisualsAnalysis.NB * VisualsAnalysis.HR).order(ByteOrder.nativeOrder())
    private var coverTex = 0
    private val specRow: ByteBuffer = ByteBuffer.allocateDirect(VisualsAnalysis.NB).order(ByteOrder.nativeOrder())
    private var hdr: Target? = null
    private val mips = ArrayList<Target>()

    override fun onSurfaceCreated(unused: GL10?, config: EGLConfig?) {
        failed = false
        drawn = false
        programs.clear()
        mips.clear()
        hdr = null
        fluid = null
        dust = null
        silk = null
        try {
            val extensions = GLES30.glGetString(GLES30.GL_EXTENSIONS).orEmpty()
            Log.i(TAG, "GPU: ${GLES30.glGetString(GLES30.GL_RENDERER)} · ${GLES30.glGetString(GLES30.GL_VERSION)} · half-float targets ${"GL_EXT_color_buffer_half_float" in extensions || "GL_EXT_color_buffer_float" in extensions}")
            if ("GL_EXT_color_buffer_half_float" !in extensions && "GL_EXT_color_buffer_float" !in extensions) throw IllegalStateException("no half-float render targets")
            // R11G11B10F is renderable only with EXT_color_buffer_float; half floats alone take RGBA16F for it.
            packedFloat = "GL_EXT_color_buffer_float" in extensions
            GLES30.glPixelStorei(GLES30.GL_UNPACK_ALIGNMENT, 1)
            for ((name, body) in VisualsShaders.PASSES) if (name !in DESKTOP_ONLY) programs[name] = program(VisualsShaders.V2, VisualsShaders.F2 + body)
            programs["dustUpdate"] = program(VisualsShaders.DUST_UPDATE, VisualsShaders.FEEDBACK_F, arrayOf("oPos", "oVel"))
            programs["dustDraw"] = program(VisualsShaders.DUST_DRAW_V, VisualsShaders.DUST_DRAW_F)
            programs["silk"] = program(VisualsShaders.SILK_V, VisualsShaders.SILK_F)
            programs["splats12"] = program(VisualsShaders.V2, VisualsShaders.F2 + TvShaders.SPLATS12)
            programs["down5"] = program(VisualsShaders.V2, VisualsShaders.F2 + TvShaders.DOWN5)
            programs["up8"] = program(VisualsShaders.V2, VisualsShaders.F2 + TvShaders.UP8)
            programs["advectSplats"] = program(VisualsShaders.V2, VisualsShaders.F2 + TvShaders.ADVECT_SPLATS)
            programs["fluidBloom"] = program(VisualsShaders.V2, VisualsShaders.F2 + TvShaders.FLUID_BLOOM)
            programs["fluidComposite"] = program(VisualsShaders.V2, VisualsShaders.F2 + TvShaders.FLUID_COMPOSITE)
            programs["compositeScrim"] = program(VisualsShaders.V2, VisualsShaders.F2 + TvShaders.COMPOSITE_SCRIM)
            quadVao = vao(floatArrayOf(-1f, -1f, 3f, -1f, -1f, 3f), 2)
            for (i in 0 until 2) {
                specTexs[i] = rTexture(VisualsAnalysis.NB, 1)
                histTexs[i] = rTexture(VisualsAnalysis.NB, VisualsAnalysis.HR)
            }
            coverTex = IntArray(1).also { GLES30.glGenTextures(1, it, 0) }[0]
            neutralCover()
            coverChanged = pendingCover != null
        } catch (error: Throwable) {
            fail(error.message ?: error.toString())
        }
    }

    override fun onSurfaceChanged(unused: GL10?, width: Int, height: Int) {
        if (failed) return
        w = width
        h = height
        try {
            hdr?.free(); mips.forEach { it.free() }; mips.clear()
            hdr = target(w, h, depth = true, channels = 3)
            var mw = w shr 1
            var mh = h shr 1
            while (mw >= 8 && mh >= 8 && mips.size < 7) { mips += target(mw, mh, channels = 3); mw = mw shr 1; mh = mh shr 1 }
            fluid?.free(); fluid = null
        } catch (error: Throwable) {
            fail(error.message ?: error.toString())
        }
    }

    override fun onDrawFrame(unused: GL10?) {
        if (failed || w == 0) {
            GLES30.glClearColor(0f, 0f, 0f, 1f); GLES30.glClear(GLES30.GL_COLOR_BUFFER_BIT)
            return
        }
        try {
            val now = (SystemClock.elapsedRealtimeNanos() - start) / 1e9
            val dt = min(0.1, now - previous).toFloat().coerceAtLeast(0f)
            previous = now
            if (coverChanged) uploadCover()
            analyse(dt, now)
            val t = now.toFloat()
            val look = when (style) {
                "dust" -> dustFrame(dt, t)
                "silk" -> silkFrame(t)
                "ambient" -> ambientFrame(t)
                else -> fluidFrame(dt, t)
            }
            val fl = fluid
            if (look.fromDye && fl != null) {
                // The fluid: its bloom and its picture straight from the dye (TvShaders).
                bloom(look.threshold) {
                    use(programs.getValue("fluidBloom")) { common(t); tex("uDye", fl.dye.read.tex); v2("dyeTexel", 2f * fl.dyeTexelX, 2f * fl.dyeTexelY); f("threshold", look.threshold) }
                    draw(mips[0])
                }
                use(programs.getValue("fluidComposite")) {
                    common(t); tex("uDye", fl.dye.read.tex); v2("dyeTexel", fl.dyeTexelX, fl.dyeTexelY); tex("uBloom", mips[0].tex); tex("uBloom2", mips[1].tex)
                    f("bloom", look.bloom); f("exposure", look.exposure * UNDER_UI_EXPOSURE); f("uScrim", 1f)
                }
            } else {
                bloom(look.threshold)
                use(programs.getValue("compositeScrim")) { tex("uHdr", hdr!!.tex); tex("uBloom", mips[0].tex); tex("uBloom2", mips[1].tex); f("bloom", look.bloom); f("exposure", look.exposure * UNDER_UI_EXPOSURE); f("uTime", t); f("uScrim", 1f) }
            }
            draw(null)
            if (!drawn) { drawn = true; onDrawn() }
            frames++
            if (now - fpsAt > 10) {
                Log.i(TAG, "$style: ${(frames / (now - fpsAt)).roundToInt()} fps at ${w}x$h")
                frames = 0
                fpsAt = now
            }
        } catch (error: Throwable) {
            fail(error.message ?: error.toString())
        }
    }

    private fun fail(reason: String) {
        if (failed) return
        failed = true
        Log.w(TAG, "Visuals unavailable: $reason")
        onFailure(reason)
    }

    // ---- Analysis ----

    private fun analyse(dt: Float, now: Double) {
        tap.latest(window, tap.delayFrames())
        spectrum.analyse(window)
        val historyRow = analysis.update(spectrum.bytes, dt, now)
        copy = 1 - copy
        specRow.clear(); specRow.put(analysis.spec); specRow.flip()
        GLES30.glBindTexture(GLES30.GL_TEXTURE_2D, specTex)
        GLES30.glTexSubImage2D(GLES30.GL_TEXTURE_2D, 0, 0, 0, VisualsAnalysis.NB, 1, GLES30.GL_RED, GLES30.GL_UNSIGNED_BYTE, specRow)
        if (historyRow) { history.position(analysis.head * VisualsAnalysis.NB); history.put(analysis.spec) }
        if (style == "silk") {
            history.position(0)
            GLES30.glBindTexture(GLES30.GL_TEXTURE_2D, histTex)
            GLES30.glTexSubImage2D(GLES30.GL_TEXTURE_2D, 0, 0, 0, VisualsAnalysis.NB, VisualsAnalysis.HR, GLES30.GL_RED, GLES30.GL_UNSIGNED_BYTE, history)
        }
    }

    // ---- Cover ----

    private fun neutralCover() {
        GLES30.glBindTexture(GLES30.GL_TEXTURE_2D, coverTex)
        val one = ByteBuffer.allocateDirect(4).order(ByteOrder.nativeOrder()).put(byteArrayOf(20, 20, 28, -1)).also { it.flip() }
        GLES30.glTexImage2D(GLES30.GL_TEXTURE_2D, 0, GLES30.GL_SRGB8_ALPHA8, 1, 1, 0, GLES30.GL_RGBA, GLES30.GL_UNSIGNED_BYTE, one)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_MIN_FILTER, GLES30.GL_LINEAR)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_MAG_FILTER, GLES30.GL_LINEAR)
        palette = CoverPalette.DEFAULT
    }

    /** The cover as a 512² square from its centre, flipped for GL (the desktop's UNPACK_FLIP_Y), mipmapped; its palette. */
    private fun uploadCover() {
        coverChanged = false
        val source = pendingCover ?: run { neutralCover(); return }
        val side = min(source.width, source.height)
        val square = Bitmap.createBitmap(source, (source.width - side) / 2, (source.height - side) / 2, side, side)
        val scaled = Bitmap.createScaledBitmap(square, COVER, COVER, true)
        val pixels = IntArray(COVER * COVER)
        scaled.getPixels(pixels, 0, COVER, 0, 0, COVER, COVER)
        palette = CoverPalette.of(pixels)
        val bytes = ByteBuffer.allocateDirect(COVER * COVER * 4).order(ByteOrder.nativeOrder())
        for (row in COVER - 1 downTo 0) for (x in 0 until COVER) {
            val p = pixels[row * COVER + x]
            bytes.put((p shr 16 and 0xFF).toByte()).put((p shr 8 and 0xFF).toByte()).put((p and 0xFF).toByte()).put(-1)
        }
        bytes.flip()
        GLES30.glBindTexture(GLES30.GL_TEXTURE_2D, coverTex)
        GLES30.glTexImage2D(GLES30.GL_TEXTURE_2D, 0, GLES30.GL_SRGB8_ALPHA8, COVER, COVER, 0, GLES30.GL_RGBA, GLES30.GL_UNSIGNED_BYTE, bytes)
        GLES30.glGenerateMipmap(GLES30.GL_TEXTURE_2D)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_MIN_FILTER, GLES30.GL_LINEAR_MIPMAP_LINEAR)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_MAG_FILTER, GLES30.GL_LINEAR)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_WRAP_S, GLES30.GL_CLAMP_TO_EDGE)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_WRAP_T, GLES30.GL_CLAMP_TO_EDGE)
    }

    // ---- Uniforms ----

    private class Program(val id: Int) {
        private val locations = HashMap<String, Int>()
        fun loc(name: String): Int = locations.getOrPut(name) { GLES30.glGetUniformLocation(id, name) }
    }

    private inner class Binder {
        lateinit var program: Program
        var unit = 0
        fun f(name: String, value: Float) { val l = program.loc(name); if (l >= 0) GLES30.glUniform1f(l, value) }
        fun v2(name: String, x: Float, y: Float) { val l = program.loc(name); if (l >= 0) GLES30.glUniform2f(l, x, y) }
        fun v3(name: String, value: FloatArray) { val l = program.loc(name); if (l >= 0) GLES30.glUniform3fv(l, 1, value, 0) }
        fun v4s(name: String, value: FloatArray) { val l = program.loc(name); if (l >= 0) GLES30.glUniform4fv(l, value.size / 4, value, 0) }
        fun m4(name: String, value: FloatArray) { val l = program.loc(name); if (l >= 0) GLES30.glUniformMatrix4fv(l, 1, false, value, 0) }
        fun tex(name: String, id: Int) {
            val l = program.loc(name)
            if (l < 0) return
            GLES30.glActiveTexture(GLES30.GL_TEXTURE0 + unit)
            GLES30.glBindTexture(GLES30.GL_TEXTURE_2D, id)
            GLES30.glUniform1i(l, unit++)
        }
        /** The desktop's common(t): time, levels, beat, size and palette. */
        fun common(t: Float) {
            f("uTime", t); f("uBass", analysis.bass); f("uMid", analysis.mid); f("uHigh", analysis.high)
            f("uBeat", analysis.beat); f("uBeatAge", analysis.beatAge); v2("uRes", w.toFloat(), h.toFloat())
            v3("uP0", palette[0]); v3("uP1", palette[1]); v3("uP2", palette[2]); v3("uP3", palette[3])
        }
    }

    private val binder = Binder()

    private inline fun use(program: Program, block: Binder.() -> Unit) {
        GLES30.glUseProgram(program.id)
        binder.program = program
        binder.unit = 0
        binder.block()
    }

    // ---- GL helpers ----

    private fun compile(type: Int, source: String): Int {
        val shader = GLES30.glCreateShader(type)
        GLES30.glShaderSource(shader, source)
        GLES30.glCompileShader(shader)
        val ok = IntArray(1)
        GLES30.glGetShaderiv(shader, GLES30.GL_COMPILE_STATUS, ok, 0)
        if (ok[0] == 0) throw IllegalStateException("shader: ${GLES30.glGetShaderInfoLog(shader)} · ${source.lineSequence().take(3).joinToString(" ")}")
        return shader
    }

    private fun program(vertex: String, fragment: String, feedback: Array<String>? = null): Program {
        val id = GLES30.glCreateProgram()
        GLES30.glAttachShader(id, compile(GLES30.GL_VERTEX_SHADER, vertex))
        GLES30.glAttachShader(id, compile(GLES30.GL_FRAGMENT_SHADER, fragment))
        if (feedback != null) GLES30.glTransformFeedbackVaryings(id, feedback, GLES30.GL_SEPARATE_ATTRIBS)
        GLES30.glLinkProgram(id)
        val ok = IntArray(1)
        GLES30.glGetProgramiv(id, GLES30.GL_LINK_STATUS, ok, 0)
        if (ok[0] == 0) throw IllegalStateException("link: ${GLES30.glGetProgramInfoLog(id)}")
        return Program(id)
    }

    private fun floats(values: FloatArray): FloatBuffer =
        ByteBuffer.allocateDirect(values.size * 4).order(ByteOrder.nativeOrder()).asFloatBuffer().put(values).also { it.flip() }

    private fun buffer(values: FloatArray, usage: Int = GLES30.GL_STATIC_DRAW): Int {
        val id = IntArray(1).also { GLES30.glGenBuffers(1, it, 0) }[0]
        GLES30.glBindBuffer(GLES30.GL_ARRAY_BUFFER, id)
        GLES30.glBufferData(GLES30.GL_ARRAY_BUFFER, values.size * 4, floats(values), usage)
        return id
    }

    private fun vao(values: FloatArray, size: Int): Int {
        val id = IntArray(1).also { GLES30.glGenVertexArrays(1, it, 0) }[0]
        GLES30.glBindVertexArray(id)
        buffer(values)
        GLES30.glEnableVertexAttribArray(0)
        GLES30.glVertexAttribPointer(0, size, GLES30.GL_FLOAT, false, 0, 0)
        GLES30.glBindVertexArray(0)
        return id
    }

    private fun rTexture(width: Int, height: Int): Int {
        val id = IntArray(1).also { GLES30.glGenTextures(1, it, 0) }[0]
        GLES30.glBindTexture(GLES30.GL_TEXTURE_2D, id)
        GLES30.glTexImage2D(GLES30.GL_TEXTURE_2D, 0, GLES30.GL_R8, width, height, 0, GLES30.GL_RED, GLES30.GL_UNSIGNED_BYTE,
                            ByteBuffer.allocateDirect(width * height).order(ByteOrder.nativeOrder()))
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_MIN_FILTER, GLES30.GL_LINEAR)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_MAG_FILTER, GLES30.GL_LINEAR)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_WRAP_S, GLES30.GL_CLAMP_TO_EDGE)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_WRAP_T, GLES30.GL_REPEAT)
        return id
    }

    private class Target(val tex: Int, val fbo: Int, val w: Int, val h: Int, private val rb: Int) {
        fun free() {
            GLES30.glDeleteTextures(1, intArrayOf(tex), 0)
            GLES30.glDeleteFramebuffers(1, intArrayOf(fbo), 0)
            if (rb != 0) GLES30.glDeleteRenderbuffers(1, intArrayOf(rb), 0)
        }
    }

    private class Twin(var read: Target, var write: Target) {
        fun swap() { val t = read; read = write; write = t }
        fun free() { read.free(); write.free() }
    }

    private fun target(width: Int, height: Int, depth: Boolean = false, channels: Int = 4): Target {
        val tex = IntArray(1).also { GLES30.glGenTextures(1, it, 0) }[0]
        GLES30.glBindTexture(GLES30.GL_TEXTURE_2D, tex)
        // As few bytes as each needs (the TV's GPU is bound by its reads): R16F, RG16F, R11G11B10F, else RGBA16F.
        val (internal, format) = when (channels) {
            1 -> GLES30.GL_R16F to GLES30.GL_RED
            2 -> GLES30.GL_RG16F to GLES30.GL_RG
            3 -> if (packedFloat) GLES30.GL_R11F_G11F_B10F to GLES30.GL_RGB else GLES30.GL_RGBA16F to GLES30.GL_RGBA
            else -> GLES30.GL_RGBA16F to GLES30.GL_RGBA
        }
        GLES30.glTexImage2D(GLES30.GL_TEXTURE_2D, 0, internal, width, height, 0, format, GLES30.GL_HALF_FLOAT, null)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_MIN_FILTER, GLES30.GL_LINEAR)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_MAG_FILTER, GLES30.GL_LINEAR)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_WRAP_S, GLES30.GL_CLAMP_TO_EDGE)
        GLES30.glTexParameteri(GLES30.GL_TEXTURE_2D, GLES30.GL_TEXTURE_WRAP_T, GLES30.GL_CLAMP_TO_EDGE)
        val fbo = IntArray(1).also { GLES30.glGenFramebuffers(1, it, 0) }[0]
        GLES30.glBindFramebuffer(GLES30.GL_FRAMEBUFFER, fbo)
        GLES30.glFramebufferTexture2D(GLES30.GL_FRAMEBUFFER, GLES30.GL_COLOR_ATTACHMENT0, GLES30.GL_TEXTURE_2D, tex, 0)
        var rb = 0
        if (depth) {
            rb = IntArray(1).also { GLES30.glGenRenderbuffers(1, it, 0) }[0]
            GLES30.glBindRenderbuffer(GLES30.GL_RENDERBUFFER, rb)
            GLES30.glRenderbufferStorage(GLES30.GL_RENDERBUFFER, GLES30.GL_DEPTH_COMPONENT24, width, height)
            GLES30.glFramebufferRenderbuffer(GLES30.GL_FRAMEBUFFER, GLES30.GL_DEPTH_ATTACHMENT, GLES30.GL_RENDERBUFFER, rb)
        }
        val status = GLES30.glCheckFramebufferStatus(GLES30.GL_FRAMEBUFFER)
        if (status != GLES30.GL_FRAMEBUFFER_COMPLETE) throw IllegalStateException("half-float target incomplete (0x${status.toString(16)})")
        GLES30.glClearColor(0f, 0f, 0f, 1f)
        GLES30.glClear(GLES30.GL_COLOR_BUFFER_BIT)
        return Target(tex, fbo, width, height, rb)
    }

    private fun twin(width: Int, height: Int, channels: Int = 4) = Twin(target(width, height, channels = channels), target(width, height, channels = channels))

    /** A full-screen pass into [target] (null: the screen). */
    private fun draw(target: Target?, fresh: Boolean = true) {
        GLES30.glBindFramebuffer(GLES30.GL_FRAMEBUFFER, target?.fbo ?: 0)
        // A pass that draws every pixel: the tiler need not load the old ones first.
        if (fresh && target != null) GLES30.glInvalidateFramebuffer(GLES30.GL_FRAMEBUFFER, 1, intArrayOf(GLES30.GL_COLOR_ATTACHMENT0), 0)
        GLES30.glViewport(0, 0, target?.w ?: if (screenW > 0) screenW else w, target?.h ?: if (screenH > 0) screenH else h)
        GLES30.glBindVertexArray(quadVao)
        GLES30.glDrawArrays(GLES30.GL_TRIANGLES, 0, 3)
    }

    private class Look(val exposure: Float, val bloom: Float, val threshold: Float, val fromDye: Boolean = false)

    /**
     * The bloom (dual Kawase, TvShaders): down from the HDR picture, or from [first] (which draws the first level), then back
     * up to the second level; the composite reads the first two (the desktop's chain ends adding them in its first level).
     */
    private fun bloom(threshold: Float, first: (() -> Unit)? = null) {
        var source = hdr!!
        val down = programs.getValue("down5")
        val levels = mips
        levels.forEachIndexed { i, mip ->
            if (i == 0 && first != null) first()
            else {
                use(down) { tex("uSrc", source.tex); v2("srcTexel", 1f / source.w, 1f / source.h); f("prefilter", if (i == 0) 1f else 0f); f("threshold", threshold) }
                draw(mip)
            }
            source = mip
        }
        GLES30.glEnable(GLES30.GL_BLEND)
        GLES30.glBlendFunc(GLES30.GL_ONE, GLES30.GL_ONE)
        val up = programs.getValue("up8")
        for (i in levels.size - 1 downTo 2) {
            use(up) { tex("uSrc", mips[i].tex); v2("srcTexel", 1f / mips[i].w, 1f / mips[i].h) }
            draw(mips[i - 1], fresh = false)
        }
        GLES30.glDisable(GLES30.GL_BLEND)
    }

    // ---- Fluid ----

    private inner class Fluid(val aspect: Float) {
        private val simH = 128
        private val simW = (simH * aspect).roundToInt()
        private val dyeH = min(1024, h)
        private val dyeW = (dyeH * aspect).roundToInt()
        val velocity = twin(simW, simH, 2)
        val pressure = twin(simW, simH, 1)
        // The dye keeps the desktop's half floats: it fades by ~1.5 % a frame, finer than R11G11B10's steps.
        val dye = twin(dyeW, dyeH, 4)
        val divergence = target(simW, simH, channels = 1)
        var angle = 0f
        val simTexelX = 1f / simW
        val simTexelY = 1f / simH
        val dyeTexelX = 1f / dyeW
        val dyeTexelY = 1f / dyeH
        fun free() { velocity.free(); pressure.free(); dye.free(); divergence.free() }
    }

    private var fluid: Fluid? = null
    private val color = FloatArray(3)

    // The splats: the velocity's gather over the two frames of a fluid step (twelve at most, TvShaders.SPLATS12); the dye
    // takes each frame's own (six at most) with its advection (TvShaders.ADVECT_SPLATS).
    private var velocitySplats = 0
    private var dyeSplats = 0
    private val velocityPoints = FloatArray(48)
    private val velocityColours = FloatArray(48)
    private val dyePoints = FloatArray(24)
    private val dyeColours = FloatArray(24)

    private fun splat(x: Float, y: Float, dx: Float, dy: Float, c: FloatArray, radius: Float) {
        if (velocitySplats < 12) {
            val k = velocitySplats++ * 4
            velocityPoints[k] = x; velocityPoints[k + 1] = y; velocityPoints[k + 2] = radius; velocityPoints[k + 3] = 0f
            velocityColours[k] = dx; velocityColours[k + 1] = dy; velocityColours[k + 2] = 0f; velocityColours[k + 3] = 0f
        }
        if (dyeSplats < 6) {
            val k = dyeSplats++ * 4
            dyePoints[k] = x; dyePoints[k + 1] = y; dyePoints[k + 2] = radius * 1.2f; dyePoints[k + 3] = 0f
            dyeColours[k] = c[0]; dyeColours[k + 1] = c[1]; dyeColours[k + 2] = c[2]; dyeColours[k + 3] = 0f
        }
    }

    private fun scaled(c: FloatArray, by: Float) = FloatArray(3) { c[it] * by }

    /** Which half of the fluid's step this frame runs (TvShaders: one step over two frames, the dye moving every frame). */
    private var phase = 0
    private var stepDt = 1f / 30
    /** The time since the last step began: a step covers it all, so the fluid keeps the music's time at any frame rate. */
    private var sinceStep = 0f

    private fun fluidFrame(dtIn: Float, t: Float): Look {
        val fl = fluid ?: Fluid(w.toFloat() / h).also { fluid = it }
        val dt = min(dtIn, 1f / 30)
        sinceStep += dtIn
        val a = analysis
        fl.angle += dt * (0.5f + a.mid * 2.2f)
        val r = 0.2f + a.bass * 0.12f
        for (i in 0 until 2) {
            val angle = fl.angle + i * Math.PI.toFloat()
            val x = 0.5f + cos(angle) * r / fl.aspect
            val y = 0.5f + sin(angle) * r
            val force = 500 + 2200 * a.mid
            val c = palette[(i * 2 + (t * 0.15f).toInt()) % 4]
            splat(x, y, -sin(angle) * force, cos(angle) * force, scaled(c, 0.03f + 0.32f * (a.bass + a.mid)), 0.0009f)
        }
        if (a.kick > 0) repeat(3) {
            val angle = random.nextFloat() * 6.283f
            val x = 0.5f + cos(angle) * 0.08f / fl.aspect
            val y = 0.5f + sin(angle) * 0.08f
            val force = 3200 + 3200 * a.kick
            val c = palette[1 + random.nextInt(3)]
            splat(x, y, cos(angle) * force, sin(angle) * force, scaled(c, 1.4f + a.kick), 0.0028f)
        }
        if (a.high > 0.22f && random.nextFloat() < a.high * 0.6f) {
            splat(random.nextFloat(), random.nextFloat(), (random.nextFloat() - 0.5f) * 800, (random.nextFloat() - 0.5f) * 800, scaled(palette[3], 0.6f), 0.0003f)
        }
        val sx = fl.simTexelX
        val sy = fl.simTexelY
        val iterations = SOLVER_STEPS
        val pressure = programs.getValue("pressure")
        fun solve(from: Int, until: Int) {
            for (i in from until until) {
                use(pressure) { v2("texel", sx, sy); tex("uPressure", fl.pressure.read.tex); tex("uDivergence", fl.divergence.tex); f("scale", if (i == 0) 0.8f else 1f) }
                draw(fl.pressure.write); fl.pressure.swap()
            }
        }
        if (phase == 0) {
            // The step's first half: the gathered splats, vorticity (its curl inside), divergence, half the solver.
            stepDt = min(sinceStep, 1f / 15)
            sinceStep = 0f
            if (velocitySplats > 0) {
                use(programs.getValue("splats12")) { tex("uTarget", fl.velocity.read.tex); f("aspect", fl.aspect); f("count", velocitySplats.toFloat()); v4s("uPts", velocityPoints); v4s("uCols", velocityColours) }
                draw(fl.velocity.write); fl.velocity.swap()
                velocitySplats = 0
            }
            use(programs.getValue("vorticity")) { v2("texel", sx, sy); tex("uVelocity", fl.velocity.read.tex); f("curl", 26f); f("dt", stepDt) }
            draw(fl.velocity.write); fl.velocity.swap()
            use(programs.getValue("divergence")) { v2("texel", sx, sy); tex("uVelocity", fl.velocity.read.tex) }; draw(fl.divergence)
            solve(0, iterations / 2)
        }
        if (phase == 1) {
            // Its second half: the rest of the solver, the pressure's gradient off the velocity, the velocity moved along.
            solve(iterations / 2, iterations)
            use(programs.getValue("gradient")) { v2("texel", sx, sy); tex("uPressure", fl.pressure.read.tex); tex("uVelocity", fl.velocity.read.tex) }
            draw(fl.velocity.write); fl.velocity.swap()
            use(programs.getValue("advect")) { v2("texel", sx, sy); v2("simTexel", sx, sy); tex("uVelocity", fl.velocity.read.tex); tex("uSource", fl.velocity.read.tex); f("dt", stepDt); f("dissipation", 0.15f) }
            draw(fl.velocity.write); fl.velocity.swap()
        }
        phase = 1 - phase
        // The dye every frame, along the newest velocity, with this frame's splats.
        use(programs.getValue("advectSplats")) {
            v2("texel", fl.dyeTexelX, fl.dyeTexelY); v2("simTexel", sx, sy); tex("uVelocity", fl.velocity.read.tex); tex("uSource", fl.dye.read.tex); f("dt", dt); f("dissipation", 0.9f)
            f("aspect", fl.aspect); f("count", dyeSplats.toFloat()); v4s("uPts", dyePoints); v4s("uCols", dyeColours)
        }
        dyeSplats = 0
        draw(fl.dye.write); fl.dye.swap()
        return Look(1f, 0.55f, 0.7f, fromDye = true)
    }

    // ---- Cover dust ----

    private inner class Dust(val side: Int) {
        val count = side * side
        private val vaos = IntArray(2)
        private val feedbacks = IntArray(2)
        var current = 0
        init {
            val position = FloatArray(count * 3)
            for (i in 0 until count) {
                position[i * 3] = ((i % side).toFloat() / (side - 1) - 0.5f) * 2
                position[i * 3 + 1] = ((i / side).toFloat() / (side - 1) - 0.5f) * 2
                position[i * 3 + 2] = (random.nextFloat() - 0.5f) * 4
            }
            val velocity = FloatArray(count * 3)
            GLES30.glGenVertexArrays(2, vaos, 0)
            GLES30.glGenTransformFeedbacks(2, feedbacks, 0)
            for (s in 0 until 2) {
                val p = buffer(position, GLES30.GL_DYNAMIC_COPY)
                val v = buffer(velocity, GLES30.GL_DYNAMIC_COPY)
                GLES30.glBindVertexArray(vaos[s])
                GLES30.glBindBuffer(GLES30.GL_ARRAY_BUFFER, p)
                GLES30.glEnableVertexAttribArray(0); GLES30.glVertexAttribPointer(0, 3, GLES30.GL_FLOAT, false, 0, 0)
                GLES30.glBindBuffer(GLES30.GL_ARRAY_BUFFER, v)
                GLES30.glEnableVertexAttribArray(1); GLES30.glVertexAttribPointer(1, 3, GLES30.GL_FLOAT, false, 0, 0)
                GLES30.glBindVertexArray(0)
                GLES30.glBindTransformFeedback(GLES30.GL_TRANSFORM_FEEDBACK, feedbacks[s])
                GLES30.glBindBufferBase(GLES30.GL_TRANSFORM_FEEDBACK_BUFFER, 0, p)
                GLES30.glBindBufferBase(GLES30.GL_TRANSFORM_FEEDBACK_BUFFER, 1, v)
                GLES30.glBindTransformFeedback(GLES30.GL_TRANSFORM_FEEDBACK, 0)
            }
            GLES30.glBindBuffer(GLES30.GL_ARRAY_BUFFER, 0)
        }
        fun vao(set: Int) = vaos[set]
        fun feedback(set: Int) = feedbacks[set]
    }

    private var dust: Dust? = null
    private val projection = FloatArray(16)
    private val view = FloatArray(16)
    private val pv = FloatArray(16)
    private val eye = FloatArray(3)

    private fun skyInto(t: Float) {
        use(programs.getValue("sky")) { common(t) }
        draw(hdr)
    }

    private fun dustFrame(dtIn: Float, t: Float): Look {
        val d = dust ?: Dust(DUST_SIDE).also { dust = it }
        val dt = min(dtIn, 1f / 30)
        val from = d.current
        val to = 1 - from
        use(programs.getValue("dustUpdate")) {
            f("uTime", t); f("uDt", dt); f("uBass", analysis.bass); f("uMid", analysis.mid); f("uKick", analysis.kick); f("uSide", d.side.toFloat()); tex("uSpec", specTex)
        }
        GLES30.glEnable(GLES30.GL_RASTERIZER_DISCARD)
        GLES30.glBindVertexArray(d.vao(from))
        GLES30.glBindTransformFeedback(GLES30.GL_TRANSFORM_FEEDBACK, d.feedback(to))
        GLES30.glBeginTransformFeedback(GLES30.GL_POINTS)
        GLES30.glDrawArrays(GLES30.GL_POINTS, 0, d.count)
        GLES30.glEndTransformFeedback()
        GLES30.glBindTransformFeedback(GLES30.GL_TRANSFORM_FEEDBACK, 0)
        GLES30.glDisable(GLES30.GL_RASTERIZER_DISCARD)
        d.current = to
        skyInto(t)
        eye[0] = sin(t * 0.13f) * 0.9f; eye[1] = 0.25f + sin(t * 0.09f) * 0.25f; eye[2] = 3.4f + sin(t * 0.07f) * 0.2f
        Matrix.perspectiveM(projection, 0, Math.toDegrees(0.8).toFloat(), w.toFloat() / h, 0.05f, 40f)
        Matrix.setLookAtM(view, 0, eye[0], eye[1], eye[2], 0f, 0f, 0f, 0f, 1f, 0f)
        Matrix.multiplyMM(pv, 0, projection, 0, view, 0)
        GLES30.glBindFramebuffer(GLES30.GL_FRAMEBUFFER, hdr!!.fbo)
        GLES30.glViewport(0, 0, w, h)
        GLES30.glEnable(GLES30.GL_BLEND)
        GLES30.glBlendFunc(GLES30.GL_ONE, GLES30.GL_ONE)
        use(programs.getValue("dustDraw")) {
            m4("uPV", pv); f("uSide", d.side.toFloat()); f("uSize", 7.2f * h / 1080 * (512f / d.side)); tex("uCover", coverTex); f("uGain", 0.14f)
        }
        GLES30.glBindVertexArray(d.vao(to))
        GLES30.glDrawArrays(GLES30.GL_POINTS, 0, d.count)
        GLES30.glDisable(GLES30.GL_BLEND)
        GLES30.glBindVertexArray(0)
        return Look(1.05f, 0.7f, 0.85f)
    }

    // ---- Silk ----

    private inner class Silk {
        val vao: Int
        val count: Int
        init {
            val cols = 220
            val rows = 130
            val uv = FloatArray(cols * rows * 2)
            for (z in 0 until rows) for (x in 0 until cols) {
                uv[(z * cols + x) * 2] = x.toFloat() / (cols - 1)
                uv[(z * cols + x) * 2 + 1] = z.toFloat() / (rows - 1)
            }
            val indices = ShortArray((cols - 1) * (rows - 1) * 6)
            var k = 0
            for (z in 0 until rows - 1) for (x in 0 until cols - 1) {
                val i = z * cols + x
                for (v in intArrayOf(i, i + 1, i + cols, i + 1, i + cols + 1, i + cols)) indices[k++] = v.toShort()
            }
            vao = IntArray(1).also { GLES30.glGenVertexArrays(1, it, 0) }[0]
            GLES30.glBindVertexArray(vao)
            buffer(uv)
            GLES30.glEnableVertexAttribArray(0)
            GLES30.glVertexAttribPointer(0, 2, GLES30.GL_FLOAT, false, 0, 0)
            val ib = IntArray(1).also { GLES30.glGenBuffers(1, it, 0) }[0]
            GLES30.glBindBuffer(GLES30.GL_ELEMENT_ARRAY_BUFFER, ib)
            val shorts: ShortBuffer = ByteBuffer.allocateDirect(indices.size * 2).order(ByteOrder.nativeOrder()).asShortBuffer().put(indices).also { it.flip() }
            GLES30.glBufferData(GLES30.GL_ELEMENT_ARRAY_BUFFER, indices.size * 2, shorts, GLES30.GL_STATIC_DRAW)
            GLES30.glBindVertexArray(0)
            count = indices.size
        }
    }

    private var silk: Silk? = null

    private fun silkFrame(t: Float): Look {
        val s = silk ?: Silk().also { silk = it }
        skyInto(t)
        eye[0] = sin(t * 0.06f) * 0.6f; eye[1] = 1.05f + sin(t * 0.05f) * 0.12f; eye[2] = 1.9f
        Matrix.perspectiveM(projection, 0, Math.toDegrees(0.85).toFloat(), w.toFloat() / h, 0.05f, 40f)
        Matrix.setLookAtM(view, 0, eye[0], eye[1], eye[2], 0f, 0.05f, -3.6f, 0f, 1f, 0f)
        Matrix.multiplyMM(pv, 0, projection, 0, view, 0)
        GLES30.glBindFramebuffer(GLES30.GL_FRAMEBUFFER, hdr!!.fbo)
        GLES30.glViewport(0, 0, w, h)
        GLES30.glEnable(GLES30.GL_DEPTH_TEST)
        GLES30.glClear(GLES30.GL_DEPTH_BUFFER_BIT)
        use(programs.getValue("silk")) {
            m4("uPV", pv); tex("uHist", histTex); f("uHead", analysis.head.toFloat()); f("uTime", t); f("uBass", analysis.bass); f("uBeat", analysis.beat)
            v3("uEye", eye); v3("uP0", palette[0]); v3("uP1", palette[1]); v3("uP2", palette[2]); v3("uP3", palette[3])
        }
        GLES30.glBindVertexArray(s.vao)
        GLES30.glDrawElements(GLES30.GL_TRIANGLES, s.count, GLES30.GL_UNSIGNED_SHORT, 0)
        GLES30.glBindVertexArray(0)
        GLES30.glDisable(GLES30.GL_DEPTH_TEST)
        return Look(1f, 0.65f, 0.8f)
    }

    // ---- Ambient cover ----

    private fun ambientFrame(t: Float): Look {
        use(programs.getValue("liquid")) { common(t); tex("uCover", coverTex); f("uAmbient", 1f) }
        draw(hdr)
        return Look(1f, 0.45f, 1.1f)
    }

    companion object {
        private const val TAG = "SnacksVisuals"
        /** The desktop's under-the-controls exposure. */
        private const val UNDER_UI_EXPOSURE = 0.78f
        /** How far the sound the tap hands over runs ahead of the speakers (the audio sink's buffer); to be measured on the TV. */
        /** The desktop's passes the TV draws its own way (TvShaders): not compiled here. */
        private val DESKTOP_ONLY = setOf("splats", "fluidShow", "down", "up", "composite")

        /** The desktop's pressure solver steps a fluid step. */
        private const val SOLVER_STEPS = 20
        private const val COVER = 512
        /** Cover dust's particles a side on the TV (the desktop's 512: a quarter of them, each twice as large). */
        private const val DUST_SIDE = 256
    }

}
