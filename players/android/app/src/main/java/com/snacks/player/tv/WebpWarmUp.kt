package com.snacks.player.tv

/**
 * Android 9 and older (Fire OS 7): the platform's libwebp (libhwui's) sets up its decoding functions on first use
 * (WebPInitUpsamplers, VP8DspInit) without a lock. Two first decodes at once can race that set-up, and one then calls a
 * function not yet set: the native crash of 11-21 15:18 (EmitFancyRGB calling address 0, under BitmapFactory.decodeStream
 * on an image-loader thread). One tiny lossy picture decoded first, on one thread, before the image loader is built
 * ([SnacksApp.newImageLoader]), sets them all up; the loader's own decodes, as parallel as ever, start on a finished set-up.
 */
object WebpWarmUp {
    /** An 8×8 lossy WebP: RIFF/WEBP with one "VP8 " chunk (cwebp 1.6.0, -q 40 -m 6 -metadata none), 70 bytes. */
    internal val PICTURE: ByteArray =
        ("524946463e000000574542505650382032000000b001009d012a0800080003805a25a8027400f4318a3400fef1a779bc2df8be1b6f2c4438afb9" +
            "8ff3bb4f856e40fc1ed00000").chunked(2).map { it.toInt(16).toByte() }.toByteArray()

    /** The decode: BitmapFactory with its default options (the fancy-upsampling RGB path). Tests replace it. */
    internal var decode: (ByteArray) -> Unit = { bytes -> android.graphics.BitmapFactory.decodeByteArray(bytes, 0, bytes.size)?.recycle() }

    /** The Android version (tests replace it). */
    internal var sdk: () -> Int = { android.os.Build.VERSION.SDK_INT }

    private var asked = false

    /** How often the picture was decoded: at most once per process. */
    @Volatile
    var decodes = 0
        private set

    /** How long the warm-up took (ns; 0 when it did not run). */
    @Volatile
    var tookNs = 0L
        private set

    /** Once per process, before the image loader is built; nothing on Android 10 and later. Never fails. */
    fun ensure() {
        synchronized(this) {
            if (asked) return
            asked = true
            if (sdk() > 28) return
            val start = System.nanoTime()
            try {
                decodes++
                decode(PICTURE)
            } catch (failure: Throwable) {
                // Without it the app is as it was before: never a reason to stop.
                runCatching { android.util.Log.w("SnacksWarmUp", "WebP warm-up failed", failure) }
            }
            tookNs = System.nanoTime() - start
            if (BuildConfig.DEBUG || BuildConfig.PERF) runCatching { android.util.Log.i("SnacksWarmUp", "WebP warm-up ${tookNs / 1000} us") }
        }
    }

    /** Tests: as at a process start. */
    internal fun reset() {
        synchronized(this) {
            asked = false
            decodes = 0
            tookNs = 0L
        }
    }
}
