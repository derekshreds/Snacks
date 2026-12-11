package com.snacks.player.tv.ui.music.visuals

import android.content.Context
import android.graphics.SurfaceTexture
import android.opengl.EGL14
import android.opengl.EGLConfig
import android.opengl.EGLExt
import android.util.Log
import android.view.Choreographer
import android.view.TextureView

/**
 * The visuals' view: a TextureView drawn by [renderer] on a GL thread of its own (OpenGL ES 3.0), one frame per display
 * frame. A TextureView, not a SurfaceView: the visuals are part of the app's window, which the TV's display hardware
 * composes on its own; a second surface makes it compose every layer on the GPU at 4K, which left the visuals and the
 * controls at 10 fps. It also fades with the screen. Its buffer is [width]×[height], scaled to the view. [onFailure] (GL
 * thread) when no OpenGL ES 3.0 context can be made.
 */
class VisualsSurface(
    context: Context,
    private val renderer: VisualsRenderer,
    private val width: Int,
    private val height: Int,
    private val onFailure: (String) -> Unit,
) : TextureView(context), TextureView.SurfaceTextureListener {

    private var thread: GlThread? = null
    @Volatile private var paused = false

    private val choreographer = Choreographer.getInstance()
    private var ticking = false
    private val tick = object : Choreographer.FrameCallback {
        override fun doFrame(frameTimeNanos: Long) {
            if (!ticking) return
            if (!paused) thread?.request()
            choreographer.postFrameCallback(this)
        }
    }

    init {
        surfaceTextureListener = this
        isFocusable = false
        isFocusableInTouchMode = false
    }

    /** Stops drawing (the app is away); [resume] starts again. */
    fun pause() { paused = true }

    fun resume() { paused = false }

    override fun onSurfaceTextureAvailable(surface: SurfaceTexture, w: Int, h: Int) {
        surface.setDefaultBufferSize(width, height)
        thread = GlThread(surface).also { it.start() }
        ticking = true
        choreographer.postFrameCallback(tick)
    }

    override fun onSurfaceTextureSizeChanged(surface: SurfaceTexture, w: Int, h: Int) {
        surface.setDefaultBufferSize(width, height)
    }

    override fun onSurfaceTextureDestroyed(surface: SurfaceTexture): Boolean {
        ticking = false
        choreographer.removeFrameCallback(tick)
        thread?.finish()
        thread = null
        return true
    }

    override fun onSurfaceTextureUpdated(surface: SurfaceTexture) = Unit

    private inner class GlThread(private val texture: SurfaceTexture) : Thread("SnacksVisualsGL") {
        private val lock = Object()
        private var wanted = false
        private var running = true

        fun request() = synchronized(lock) { wanted = true; lock.notifyAll() }

        /** Stops the thread and waits for it to release its context and surface (the texture goes after this). */
        fun finish() {
            synchronized(lock) { running = false; lock.notifyAll() }
            runCatching { join(2000) }
        }

        override fun run() {
            val display = EGL14.eglGetDisplay(EGL14.EGL_DEFAULT_DISPLAY)
            val version = IntArray(2)
            if (!EGL14.eglInitialize(display, version, 0, version, 1)) return onFailure("EGL unavailable")
            val configs = arrayOfNulls<EGLConfig>(1)
            val found = IntArray(1)
            val spec = intArrayOf(
                EGL14.EGL_RED_SIZE, 8, EGL14.EGL_GREEN_SIZE, 8, EGL14.EGL_BLUE_SIZE, 8, EGL14.EGL_ALPHA_SIZE, 8,
                EGL14.EGL_RENDERABLE_TYPE, EGLExt.EGL_OPENGL_ES3_BIT_KHR, EGL14.EGL_SURFACE_TYPE, EGL14.EGL_WINDOW_BIT, EGL14.EGL_NONE,
            )
            if (!EGL14.eglChooseConfig(display, spec, 0, configs, 0, 1, found, 0) || found[0] == 0) return onFailure("no OpenGL ES 3.0 config")
            val context = EGL14.eglCreateContext(display, configs[0], EGL14.EGL_NO_CONTEXT, intArrayOf(EGL14.EGL_CONTEXT_CLIENT_VERSION, 3, EGL14.EGL_NONE), 0)
            if (context == EGL14.EGL_NO_CONTEXT) return onFailure("no OpenGL ES 3.0 context")
            val surface = EGL14.eglCreateWindowSurface(display, configs[0], texture, intArrayOf(EGL14.EGL_NONE), 0)
            if (surface == EGL14.EGL_NO_SURFACE || !EGL14.eglMakeCurrent(display, surface, surface, context)) {
                EGL14.eglDestroyContext(display, context)
                return onFailure("no window surface")
            }
            val size = IntArray(2)
            try {
                renderer.onSurfaceCreated(null, null)
                renderer.onSurfaceChanged(null, width, height)
                while (true) {
                    val go = synchronized(lock) {
                        while (running && !wanted) lock.wait()
                        wanted = false
                        running
                    }
                    if (!go) break
                    // The TextureView sets its buffers back to its own size when it makes its layer again (the app back in
                    // front after the TV slept), and says nothing: the picture would fill only a corner. Ours again.
                    // (That frame is drawn at the size it has.)
                    if (EGL14.eglQuerySurface(display, surface, EGL14.EGL_WIDTH, size, 0) && EGL14.eglQuerySurface(display, surface, EGL14.EGL_HEIGHT, size, 1)) {
                        if (size[0] != width || size[1] != height) texture.setDefaultBufferSize(width, height)
                        renderer.screen(size[0], size[1])
                    }
                    renderer.onDrawFrame(null)
                    if (!EGL14.eglSwapBuffers(display, surface)) Log.w("SnacksVisuals", "swap failed: 0x${Integer.toHexString(EGL14.eglGetError())}")
                }
            } catch (_: InterruptedException) {
            } finally {
                EGL14.eglMakeCurrent(display, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_CONTEXT)
                EGL14.eglDestroySurface(display, surface)
                EGL14.eglDestroyContext(display, context)
            }
        }
    }
}
