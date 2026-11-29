package com.snacks.player.tv.ui.home

import android.content.Context
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.unit.Density
import androidx.compose.ui.unit.dp
import coil.request.CachePolicy
import coil.request.ImageRequest
import coil.request.SuccessResult
import coil.size.Precision
import coil.size.Scale
import com.snacks.player.tv.HeroLog
import com.snacks.player.tv.api.Item
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.asCoroutineDispatcher
import kotlinx.coroutines.delay

/**
 * The Home hero's art, made ready before it shows: each title's logo decoded at the hero's size, kept here by its address
 * (a store of its own, so the logos of the rows on screen are not pushed out of the image cache by the posters), and the
 * stage picture decoded into the image cache with the very request the stage draws it with. A title change waits for
 * these and then plays; nothing ever arrives late, and a title with a logo never shows its name in text.
 */
internal interface HeroArt {
    /** The logo at [url], already decoded (no wait), else null. */
    fun ready(url: String): ImageBitmap?

    /** The logo at [url] would not load lately: the name shows in text (and it is tried again later). */
    fun failed(url: String): Boolean

    /** Decodes the logo at [url] (or finds it decoded); null when it will not load. [ahead]: made ready ahead of time, on
     *  the quiet background thread; otherwise for a change waiting on it now. */
    suspend fun logo(url: String, ahead: Boolean = false): ImageBitmap?

    /** Decodes the stage picture into the image cache with the stage's own [request]. [ahead]: made ready ahead of time on
     *  the quiet thread and kept (a few titles: [StagePictures]), so the change that brings it finds it at once. */
    suspend fun picture(request: ImageRequest, ahead: Boolean = false)

    /** Fetches the stage picture at [url] into the disk cache only (no full decode), ahead of time. */
    suspend fun pictureAhead(url: String)

    /** Lays out [model]'s hero text once off the main thread, so its block builds quickly ([ahead]: on the quiet thread). */
    suspend fun text(model: HeroModel, ahead: Boolean = false)

    /** (Timing builds, `hwidle`:) the pictures made ahead copied to hardware bitmaps, each only once Home is idle. */
    suspend fun harden(busy: () -> Boolean) {}

    /** (Timing builds, `prepidle`:) the pictures made ahead handed to the GPU (their upload queued), each only once Home is idle. */
    suspend fun prepare(busy: () -> Boolean) {}
}

/** No art at all (previews and tests): every title shows its name. */
internal object NoHeroArt : HeroArt {
    override fun ready(url: String): ImageBitmap? = null
    override fun failed(url: String) = true
    override suspend fun logo(url: String, ahead: Boolean): ImageBitmap? = null
    override suspend fun picture(request: ImageRequest, ahead: Boolean) {}
    override suspend fun pictureAhead(url: String) {}
    override suspend fun text(model: HeroModel, ahead: Boolean) {}
}

/** The hero logo's box on the TV stage: 640 × 180 px (home-geometry.js:73), the logo contained bottom-left. */
internal val HERO_LOGO_WIDTH = 320.dp
internal val HERO_LOGO_HEIGHT = 90.dp

/** The words' share of the tallest stage (HomeFit.HERO_FULL less the logo and the room under it) at Small. */
private val HERO_WORDS = 102.dp

/**
 * The stage's logo box at the text size (Settings › Text size): as designed at Small; as the words under it grow, the
 * logo gives way by as much, so the tallest stage keeps its height and its room under the top bar.
 */
@androidx.compose.runtime.Composable
internal fun heroLogoHeight(): androidx.compose.ui.unit.Dp = HERO_LOGO_HEIGHT - HERO_WORDS * (com.snacks.player.tv.ui.LocalTextScale.current - 1f)

/** The logo's address for a title, as the hero asks for it. */
internal fun heroLogoUrl(base: String?, path: String?): String? = com.snacks.player.tv.data.Artwork.url(base, path, 640)

/** A title's logo path (its own, else its show's), as [HeroModel] reads it. */
internal fun heroLogoPath(item: Item): String? = item.artwork.logo ?: item.grandparent?.artwork?.logo

/** A title's stage picture path, as [HeroModel] reads it. */
internal fun heroBackdropPath(item: Item): String? =
    item.artwork.backdrop ?: item.artwork.backdropTextless ?: item.grandparent?.artwork?.backdrop ?: item.parent?.artwork?.backdrop

/**
 * The hero art from the image loader. Logos are decoded exactly as the hero's image always asked for them (its box's
 * size, contained, the inexact size an image view uses), so they look as before.
 */
internal class CoilHeroArt(
    context: Context,
    private val density: Density,
    private val fonts: androidx.compose.ui.text.font.FontFamily.Resolver,
    private val titleStyle: androidx.compose.ui.text.TextStyle,
) : HeroArt {
    private val app = context.applicationContext

    override suspend fun text(model: HeroModel, ahead: Boolean) {
        kotlinx.coroutines.withContext(if (ahead) HeroLogos.quiet else kotlinx.coroutines.Dispatchers.Default) {
            HeroLog.timed(if (ahead) "text-ahead" else "text-change", model.item.id) { warmHeroText(model, fonts, density, titleStyle) }
        }
    }

    override fun ready(url: String): ImageBitmap? = HeroLogos.get(url)

    override fun failed(url: String): Boolean = HeroLogos.failed(url)

    override suspend fun logo(url: String, ahead: Boolean): ImageBitmap? {
        HeroLogos.get(url)?.let { return it }
        val (w, h) = with(density) { HERO_LOGO_WIDTH.roundToPx() to HERO_LOGO_HEIGHT.roundToPx() }
        val request = ImageRequest.Builder(app).data(url).size(w, h).scale(Scale.FIT).precision(Precision.INEXACT).crossfade(false)
            .apply { if (ahead) quiet(this) }
            .build()
        // (Its decode, and on Android 9 the hardware bitmap's upload by the render thread, are in this span.)
        val started = HeroLog.now()
        val result = attempt { coil.Coil.imageLoader(app).execute(request) }
        HeroLog.span(if (ahead) "logo-ahead" else "logo-change", "${shortName(url)} ${(result as? SuccessResult)?.dataSource ?: "failed"}", started)
        if (result == null) return null
        val bitmap = ((result as? SuccessResult)?.drawable as? android.graphics.drawable.BitmapDrawable)?.bitmap
        if (bitmap == null) {
            // It will not load (or is not a picture): the name in text, and it is tried again in a minute.
            HeroLogos.fail(url)
            return null
        }
        return HeroLogos.put(url, bitmap)
    }

    override suspend fun picture(request: ImageRequest, ahead: Boolean) {
        val asked = if (ahead) request.newBuilder().apply { quiet(this) }.build() else request
        // (Fetch, decode and bake, or a memory hit, are in this span; the bake alone is logged by StageBake.)
        val started = HeroLog.now()
        val result = attempt { coil.Coil.imageLoader(app).execute(asked) } as? SuccessResult
        HeroLog.span(if (ahead) "picture-ahead" else "picture-change", "${shortName(request.data.toString())} ${result?.dataSource ?: "failed"}", started)
        if (result == null) return
        val bitmap = (result.drawable as? android.graphics.drawable.BitmapDrawable)?.bitmap ?: return
        // Its upload to the GPU is queued now, before the change that shows it (a no-op when it is already there).
        // (Timing builds, `prepidle`: a picture made ahead is handed over later, once Home is idle: [prepare].)
        val later = ahead && com.snacks.player.tv.PerfSwitches.prepIdle
        if (bitmap.config != android.graphics.Bitmap.Config.HARDWARE && !later) bitmap.prepareToDraw()
        // Kept, so the image cache still finds it (through its weak references) when the posters have pushed it out.
        if (ahead) result.memoryCacheKey?.let { StagePictures.keep(it, bitmap) }
    }

    override suspend fun harden(busy: () -> Boolean) {
        if (!com.snacks.player.tv.PerfSwitches.hwIdle || android.os.Build.VERSION.SDK_INT < android.os.Build.VERSION_CODES.O) return
        for ((key, ordinary) in StagePictures.ordinary()) {
            // Only once Home is idle; a key while it waits puts it off (to the next idle, the next round of work ahead).
            if (!awaitIdle(busy)) return
            val keys = com.snacks.player.tv.ui.KeyActivity.count
            val started = HeroLog.now()
            val hardware = kotlinx.coroutines.withContext(HeroLogos.quiet) {
                if (com.snacks.player.tv.ui.KeyActivity.count != keys) null
                else runCatching { ordinary.copy(android.graphics.Bitmap.Config.HARDWARE, false) }.getOrNull()
            } ?: continue
            HeroLog.span("hwcopy-idle", "${hardware.width}x${hardware.height}", started)
            // The same pixels from now on: in the store, and in the image cache the stage asks.
            StagePictures.replace(key, ordinary, hardware)
            coil.Coil.imageLoader(app).memoryCache?.let { cache ->
                cache[key]?.takeIf { it.bitmap === ordinary }?.let { old -> cache[key] = coil.memory.MemoryCache.Value(hardware, old.extras) }
            }
        }
    }

    override suspend fun prepare(busy: () -> Boolean) {
        if (!com.snacks.player.tv.PerfSwitches.prepIdle) return
        for ((key, ordinary) in StagePictures.unprepared()) {
            // Only once Home is idle; a key while it waits puts it off (to the next idle, the next round of work ahead).
            if (!awaitIdle(busy)) return
            // On Android 9 the call only queues the upload on the render thread: this span is the call, not the upload
            // (that shows in the frame stats if a key's frame comes while it runs).
            val started = HeroLog.now()
            ordinary.prepareToDraw()
            HeroLog.span("prepare-idle", "${ordinary.width}x${ordinary.height}", started)
            StagePictures.prepared(key, ordinary)
        }
    }

    /** No key for 400 ms and no frame drawn for the last 250 of them, no change preparing or playing. False without a
     *  frame counter (nothing can tell that the screen is idle then). */
    private suspend fun awaitIdle(busy: () -> Boolean): Boolean {
        if (!com.snacks.player.tv.DrawnFrames.live) return false
        while (true) {
            val keys = com.snacks.player.tv.ui.KeyActivity.count
            delay(150)
            val frames = com.snacks.player.tv.DrawnFrames.count
            delay(250)
            if (com.snacks.player.tv.ui.KeyActivity.count == keys && com.snacks.player.tv.DrawnFrames.count == frames && !busy()) return true
        }
    }

    private fun shortName(url: String): String = url.substringAfterLast('/').substringBefore('?').take(20)

    override suspend fun pictureAhead(url: String) {
        // A tiny decode with no memory cache: the bytes land in the disk cache, so the real picture is only a decode away.
        val request = ImageRequest.Builder(app).data(url).size(32, 18).allowHardware(false)
            .memoryCachePolicy(CachePolicy.DISABLED).apply { quiet(this) }.build()
        attempt { coil.Coil.imageLoader(app).execute(request) }
    }

    /** [block]'s result, or null if it threw (a cancelled wait still cancels). */
    private suspend fun <T> attempt(block: suspend () -> T): T? = try {
        block()
    } catch (cancelled: kotlinx.coroutines.CancellationException) {
        throw cancelled
    } catch (error: Exception) {
        null
    }

    private fun quiet(builder: ImageRequest.Builder) {
        val quiet = HeroLogos.quiet
        builder.interceptorDispatcher(quiet).fetcherDispatcher(quiet).decoderDispatcher(quiet).transformationDispatcher(quiet)
    }
}

/**
 * The decoded logos, for the whole app (Back to Home finds them still there), at most [BYTES] of them, least recently
 * used first out; and the ones that would not load, for a minute.
 */
internal object HeroLogos {
    private const val BYTES = 16 * 1024 * 1024
    private const val FAILED_MS = 60_000L

    private val store = object : android.util.LruCache<String, android.graphics.Bitmap>(BYTES) {
        override fun sizeOf(key: String, value: android.graphics.Bitmap): Int = runCatching { value.allocationByteCount }.getOrDefault(0).coerceAtLeast(1)
    }
    private val images = HashMap<android.graphics.Bitmap, ImageBitmap>()
    private val failures = HashMap<String, Long>()

    /** One quiet background thread (low priority) for everything made ahead: it never competes with a frame. */
    val quiet: CoroutineDispatcher by lazy {
        java.util.concurrent.Executors.newSingleThreadExecutor { task ->
            Thread({
                android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_BACKGROUND)
                task.run()
            }, "hero-ahead").apply { isDaemon = true }
        }.asCoroutineDispatcher()
    }

    @Synchronized
    fun get(url: String): ImageBitmap? = store.get(url)?.let { bitmap -> images.getOrPut(bitmap) { bitmap.asImageBitmap() } }

    @Synchronized
    fun put(url: String, bitmap: android.graphics.Bitmap): ImageBitmap {
        failures.remove(url)
        store.put(url, bitmap)
        // Images for bitmaps no longer kept are let go.
        val kept = store.snapshot().values.toHashSet()
        images.keys.retainAll(kept)
        return images.getOrPut(bitmap) { bitmap.asImageBitmap() }
    }

    @Synchronized
    fun fail(url: String) {
        failures[url] = System.currentTimeMillis()
    }

    @Synchronized
    fun failed(url: String): Boolean {
        val at = failures[url] ?: return false
        if (System.currentTimeMillis() - at < FAILED_MS) return true
        failures.remove(url)
        return false
    }

    /** How many logos are kept and their bytes (for the memory line). */
    @Synchronized
    fun stats(): Pair<Int, Long> = store.snapshot().size to store.size().toLong()

    /** Marks [urls] as just used, so the ones the next move needs are the last to go. */
    @Synchronized
    fun touch(urls: List<String>) {
        urls.forEach { store.get(it) }
    }
}

/**
 * The stage pictures made ready ahead for the titles a move brings next (at most [COUNT], the most recent kept): held
 * here so the image cache, whose own share is mostly posters, still finds them when the change comes.
 */
internal object StagePictures {
    const val COUNT = 4

    private class Kept(val key: coil.memory.MemoryCache.Key, var bitmap: android.graphics.Bitmap, var prepared: Boolean = false)

    private val kept = LinkedHashMap<String, Kept>()

    @Synchronized
    fun keep(key: coil.memory.MemoryCache.Key, bitmap: android.graphics.Bitmap) {
        // (Timing builds, `nokeep`:) only the image cache's own share holds them.
        if (com.snacks.player.tv.PerfSwitches.noKeep) return
        val name = key.toString()
        val before = kept.remove(name)
        kept[name] = Kept(key, bitmap, prepared = before?.bitmap === bitmap && before.prepared)
        while (kept.size > COUNT) kept.remove(kept.keys.first())
    }

    /** (Timing builds, `prepidle`:) the kept ordinary pictures not yet handed to the GPU, most recent first. */
    @Synchronized
    fun unprepared(): List<Pair<coil.memory.MemoryCache.Key, android.graphics.Bitmap>> =
        kept.values.reversed().filter { !it.prepared && it.bitmap.config != android.graphics.Bitmap.Config.HARDWARE }.map { it.key to it.bitmap }

    /** [bitmap] was handed to the GPU (its upload queued). */
    @Synchronized
    fun prepared(key: coil.memory.MemoryCache.Key, bitmap: android.graphics.Bitmap) {
        kept[key.toString()]?.takeIf { it.bitmap === bitmap }?.prepared = true
    }

    /** The kept pictures still ordinary bitmaps (for `hwidle`'s copy), most recent first. */
    @Synchronized
    fun ordinary(): List<Pair<coil.memory.MemoryCache.Key, android.graphics.Bitmap>> =
        kept.values.reversed().filter { it.bitmap.config != android.graphics.Bitmap.Config.HARDWARE }.map { it.key to it.bitmap }

    /** [from] was copied to [to] (the same pixels): kept as that from now on. */
    @Synchronized
    fun replace(key: coil.memory.MemoryCache.Key, from: android.graphics.Bitmap, to: android.graphics.Bitmap) {
        kept[key.toString()]?.takeIf { it.bitmap === from }?.bitmap = to
    }

    /** How many are kept, their bytes, and how many are hardware bitmaps (for the memory line). */
    @Synchronized
    fun stats(): Triple<Int, Long, Int> = Triple(
        kept.size,
        kept.values.sumOf { runCatching { it.bitmap.allocationByteCount.toLong() }.getOrDefault(0L) },
        kept.values.count { it.bitmap.config == android.graphics.Bitmap.Config.HARDWARE },
    )
}

/**
 * Keeps the hero art ahead of focus, most wanted first, only while Home is still (no key for a moment, no title change
 * preparing or playing), one piece at a time on the quiet thread, so it never takes a frame from a move:
 *  1. the [nearest] titles (the cards a move brings next) get everything their change needs: the logo decoded, the
 *     stage picture decoded with its scrims and kept ([picture] builds the stage's own request), the text laid out;
 *  2. the logos of the rest of [items] (the rows on screen);
 *  3. the next few titles' stage pictures fetched to disk.
 * Starts over whenever the list changes (each focus).
 */
internal suspend fun keepHeroArtAhead(
    art: HeroArt,
    base: String?,
    items: List<Item>,
    busy: () -> Boolean,
    picture: (HeroModel) -> ImageRequest? = { null },
    pictures: Int = Int.MAX_VALUE,
    pictureFrom: Int = 0,
    nearest: Int = 4,
    disk: Int = 4,
) {
    if (base == null) return
    // (Timing builds, `perflog`: one line for the whole round, from its start to its end or its being dropped.)
    val started = HeroLog.now()
    var finished = false
    try {
        aheadRound(art, base, items, busy, picture, pictures, pictureFrom, nearest, disk)
        finished = true
    } finally {
        HeroLog.span("ahead", "${items.size} titles ${if (finished) "done" else "dropped"}", started)
    }
}

private suspend fun aheadRound(
    art: HeroArt,
    base: String,
    items: List<Item>,
    busy: () -> Boolean,
    picture: (HeroModel) -> ImageRequest?,
    pictures: Int,
    pictureFrom: Int,
    nearest: Int,
    disk: Int,
) {
    // (Timing builds, `aheadvert`:) one wait for a still Home, then the pieces back to back while it stays still.
    val pace = Pace(busy, quick = com.snacks.player.tv.PerfSwitches.aheadVert)
    val started = HeroLog.now()
    var made = 0
    for ((at, item) in items.take(nearest).withIndex()) {
        pace.still()
        val model = kotlinx.coroutines.withContext(HeroLogos.quiet) { runCatching { HeroModel.of(item, System.currentTimeMillis()) }.getOrNull() } ?: continue
        heroLogoUrl(base, model.logo)?.let { url -> if (art.ready(url) == null && !art.failed(url)) art.logo(url, ahead = true) }
        // A title without a stage picture takes no slot: the slots go on to the next titles that have one.
        picture(model)?.takeIf { at >= pictureFrom && made < pictures }?.let { request ->
            made++
            pace.still()
            art.picture(request, ahead = true)
        }
        art.text(model, ahead = true)
        // (Timing builds' `textahead`:) its stage words laid out ahead too, in a still moment (StageText).
        if (com.snacks.player.tv.PerfSwitches.textAhead) {
            pace.still()
            StageText.warm(model)
        }
    }
    // (Timing builds, `perflog`:) the nearest titles' art is ready: from the round's start (the focus) to now.
    HeroLog.span("ahead-near", "${minOf(nearest, items.size)} titles $made pictures", started)
    // (Timing builds, `hwidle` / `prepidle`:) the pictures just made, handed to the GPU once Home is idle.
    art.harden(busy)
    art.prepare(busy)
    val logos = items.mapNotNull { heroLogoUrl(base, heroLogoPath(it)) }.distinct()
    for (url in logos) {
        if (art.ready(url) != null || art.failed(url)) continue
        pace.still()
        art.logo(url, ahead = true)
    }
    HeroLogos.touch(logos.take(12).reversed())
    for (item in items.drop(nearest).take(disk)) {
        val path = heroBackdropPath(item) ?: continue
        val url = com.snacks.player.tv.data.Artwork.url(base, path, if (com.snacks.player.tv.PerfSwitches.art960) 960 else 1280) ?: continue
        pace.still()
        art.pictureAhead(url)
    }
}

/**
 * The wait before each piece of work made ahead: a still Home ([awaitStill]) every time, or, when [quick] (timing builds,
 * `aheadvert`), once, and again only after a key has come or while a change prepares or plays; otherwise the next piece
 * goes at once.
 */
private class Pace(private val busy: () -> Boolean, private val quick: Boolean) {
    private var keys = -1

    suspend fun still() {
        if (quick && keys == com.snacks.player.tv.ui.KeyActivity.count && !busy()) return
        awaitStill(busy)
        keys = com.snacks.player.tv.ui.KeyActivity.count
    }
}

/** How long Home must be still (no key anywhere) before art is made ahead. */
private const val STILL_MS = 350L

private suspend fun awaitStill(busy: () -> Boolean) {
    while (true) {
        val keys = com.snacks.player.tv.ui.KeyActivity.count
        delay(STILL_MS)
        if (com.snacks.player.tv.ui.KeyActivity.count != keys || busy()) continue
        // (Timing builds, `aheadidle`:) also no frame drawn for a moment: nothing on screen is still settling.
        if (!com.snacks.player.tv.PerfSwitches.aheadIdle || !com.snacks.player.tv.DrawnFrames.live) return
        val frames = com.snacks.player.tv.DrawnFrames.count
        delay(IDLE_MS)
        if (com.snacks.player.tv.DrawnFrames.count == frames && com.snacks.player.tv.ui.KeyActivity.count == keys && !busy()) return
    }
}

/** (Timing builds, `aheadidle`:) how long no frame may be drawn before art is made ahead. */
private const val IDLE_MS = 250L
