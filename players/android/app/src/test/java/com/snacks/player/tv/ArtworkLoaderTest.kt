package com.snacks.player.tv

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import androidx.test.core.app.ApplicationProvider
import coil.request.CachePolicy
import coil.request.ImageRequest
import coil.request.SuccessResult
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.GraphicsMode
import java.util.concurrent.CopyOnWriteArrayList

/** The image loader's start: on Android 9 and older one WebP decode on one thread comes before any of the loader's. */
@RunWith(RobolectricTestRunner::class)
@GraphicsMode(GraphicsMode.Mode.NATIVE)
class ArtworkLoaderTest {
    private val events = CopyOnWriteArrayList<String>()
    private val realDecode = WebpWarmUp.decode
    private val realSdk = WebpWarmUp.sdk

    @After
    fun restore() {
        WebpWarmUp.decode = realDecode
        WebpWarmUp.sdk = realSdk
    }

    private fun app() = ApplicationProvider.getApplicationContext<SnacksApp>()

    @Test
    fun theWarmUpPictureIsATinyLossyVp8WebP() {
        val bytes = WebpWarmUp.PICTURE
        fun ascii(at: Int) = String(bytes, at, 4, Charsets.US_ASCII)
        fun byte(at: Int) = bytes[at].toInt() and 0xff
        fun le32(at: Int) = byte(at) or (byte(at + 1) shl 8) or (byte(at + 2) shl 16) or (byte(at + 3) shl 24)
        assertEquals(70, bytes.size)
        assertEquals("RIFF", ascii(0))
        assertEquals(bytes.size - 8, le32(4))
        assertEquals("WEBP", ascii(8))
        // One chunk, filling the file: "VP8 " is lossy ("VP8L" would be lossless, "VP8X" the extended format).
        assertEquals("VP8 ", ascii(12))
        assertEquals(bytes.size - 20, le32(16))
        // A VP8 key frame (bit 0 of its frame tag clear), its start code 9d 01 2a, 8 × 8.
        assertEquals(0, byte(20) and 1)
        assertEquals(listOf(0x9d, 0x01, 0x2a), (23..25).map(::byte))
        assertEquals(8, (byte(26) or (byte(27) shl 8)) and 0x3fff)
        assertEquals(8, (byte(28) or (byte(29) shl 8)) and 0x3fff)
        // The platform's decoder reads it (Robolectric's native graphics: Android's own BitmapFactory and Skia).
        val bitmap = BitmapFactory.decodeByteArray(bytes, 0, bytes.size)
        assertNotNull("decoded", bitmap)
        assertEquals(8, bitmap.width)
        assertEquals(8, bitmap.height)
    }

    @Test
    fun onAndroid9TheWarmUpRunsOnceBeforeTheImageLoaderIsBuilt() {
        WebpWarmUp.reset()
        WebpWarmUp.sdk = { 28 }
        WebpWarmUp.decode = { bytes ->
            events += "warm-up"
            realDecode(bytes)
        }
        val loader = app().newImageLoader()
        events += "loader built"
        // Asked again (and from several threads at once): nothing more.
        app().newImageLoader()
        (1..8).map { Thread { WebpWarmUp.ensure() }.apply { start() } }.forEach { it.join() }
        // A decode of the loader's comes after it.
        val png = java.io.File(app().cacheDir, "artwork-test.png")
        png.outputStream().use { Bitmap.createBitmap(4, 4, Bitmap.Config.ARGB_8888).compress(Bitmap.CompressFormat.PNG, 100, it) }
        val request = ImageRequest.Builder(app()).data(png)
            .memoryCachePolicy(CachePolicy.DISABLED).diskCachePolicy(CachePolicy.DISABLED).allowHardware(false)
            .listener(onSuccess = { _, _ -> events += "loader decode" })
            .build()
        // Off the main thread (the loader's work hops onto it, which runs here only as the looper is idled), bounded.
        val done = java.util.concurrent.CompletableFuture<coil.request.ImageResult>()
        Thread { runCatching { runBlocking { loader.execute(request) } }.fold({ done.complete(it) }, { done.completeExceptionally(it) }) }.start()
        val until = System.currentTimeMillis() + 20_000
        while (!done.isDone && System.currentTimeMillis() < until) {
            org.robolectric.Shadows.shadowOf(android.os.Looper.getMainLooper()).idle()
            Thread.sleep(5)
        }
        val result = done.get(1, java.util.concurrent.TimeUnit.SECONDS)
        assertTrue("the loader decodes ($result)", result is SuccessResult)
        assertEquals("one warm-up", 1, WebpWarmUp.decodes)
        assertEquals(listOf("warm-up", "loader built", "loader decode"), events.toList())
    }

    @Test
    fun onAndroid10AndLaterThereIsNoWarmUp() {
        WebpWarmUp.reset()
        WebpWarmUp.sdk = { 29 }
        WebpWarmUp.decode = { events += "warm-up" }
        assertNotNull(app().newImageLoader())
        assertEquals(0, WebpWarmUp.decodes)
        assertTrue(events.isEmpty())
    }

    @Test
    fun aWarmUpThatFailsIsSwallowed() {
        for (failure in listOf<Throwable>(IllegalStateException("not a picture"), OutOfMemoryError("no room"))) {
            WebpWarmUp.reset()
            WebpWarmUp.sdk = { 28 }
            WebpWarmUp.decode = { throw failure }
            assertNotNull("the loader is built after ${failure.javaClass.simpleName}", app().newImageLoader())
            assertEquals(1, WebpWarmUp.decodes)
        }
    }

    /**
     * What the warm-up costs here (Robolectric's native BitmapFactory on this computer; the TV's CPU is slower). A PNG is
     * decoded first, so the native graphics library is loaded (the TV's is, by its zygote) and only WebP's first decode
     * is timed.
     */
    @Test
    fun whatTheWarmUpCosts() {
        val png = java.io.ByteArrayOutputStream().also { Bitmap.createBitmap(2, 2, Bitmap.Config.ARGB_8888).compress(Bitmap.CompressFormat.PNG, 100, it) }.toByteArray()
        BitmapFactory.decodeByteArray(png, 0, png.size)?.recycle()
        WebpWarmUp.reset()
        WebpWarmUp.sdk = { 28 }
        WebpWarmUp.ensure()
        val first = WebpWarmUp.tookNs
        val again = (1..30).map {
            val start = System.nanoTime()
            BitmapFactory.decodeByteArray(WebpWarmUp.PICTURE, 0, WebpWarmUp.PICTURE.size)?.recycle()
            System.nanoTime() - start
        }.sorted()
        println("WebP warm-up: %.2f ms (the first in this process); a decode of the picture after it: median %.3f ms, slowest %.3f ms".format(first / 1e6, again[again.size / 2] / 1e6, again.last() / 1e6))
        assertEquals(1, WebpWarmUp.decodes)
    }
}
