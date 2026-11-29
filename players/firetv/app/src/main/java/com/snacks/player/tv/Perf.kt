package com.snacks.player.tv

import android.app.Activity
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.SystemClock
import android.util.Log
import android.view.FrameMetrics
import android.view.KeyEvent
import java.io.File

/**
 * Timing switches for debug and benchmark builds only ([BuildConfig.PERF]): the launch extra `perf` (a comma list) turns
 * single costs of the Home stage off or on, so each can be timed against the same build on the TV. Release builds never
 * read the extra and keep the defaults (today's behaviour).
 *  - `art960`: the stage picture decoded at 960 px wide (the default is 1280), scaled up by the GPU
 *  - `nofade`: the stage picture appears without a cross-fade
 *  - `noshadow`: the lifted tile has no shadow
 *  - `noscrim`: the stage has no scrims over its picture
 *  - `noart`: the stage has no picture
 *  - `nobake`: the stage scrims are drawn live over the picture (the default bakes them into it once per title)
 *  - `nohw`: pictures decode to ordinary bitmaps, uploaded when first drawn (the default is hardware bitmaps, which
 *    Android 9 uploads on the render thread as they decode)
 * Home's render-thread suspects (batch 10; each one off, to time what it costs, or the candidate fix on):
 *  - `raise0`: Home's stage not raised (batch 5's geometry: the rail 24 dp shorter, the next row's cards hidden)
 *  - `nopeek`: the rows below the current one at full strength (no .5 layer each)
 *  - `nofoot`: no footlight (the spotlight pool under the lit card)
 *  - `norailfade`: the rail without its soft edges (no offscreen layer for it at all)
 *  - `railbands`: the candidate fix: the rail's soft edges drawn on two small layers (top and foot bands) instead of
 *    one layer the size of the rail; the same pixels
 *  - `nohero`: the stage never changes title (its text, picture and the work before a change)
 *  - `noahead`: nothing is made ready ahead of focus (logos, pictures, text)
 * The stage picture's change (batch 11 candidates; each keeps the look at rest and the same 100 ms cross-fade):
 *  - `artsettle`: the text change leads; the new picture is decoded, uploaded and cross-faded only once Home is still
 *    (no key for 300 ms) and the text change has ended, so none of it lands on a moving frame
 *  - `artafter`: the new picture cross-fades as soon as the text change has ended (no wait for stillness)
 *  - `art5`: batch 5's picture path exactly: the picture follows the title as it changes (not the text), asked for then,
 *    cross-fading when it lands (a picture already in memory swaps without a cross-fade, as batch 5 did), none made
 *    ahead, and the text change never waits for it
 *  - `artopaque`: the baked picture is marked opaque, so it is drawn without blending (it has no transparent pixel)
 * Swap-time work added since batch 5 (batch 12 candidates; each moves or drops work only, never a pixel):
 *  - `hwpicture`: the baked stage picture is handed to the GPU once, as a hardware bitmap, when it is baked (off the
 *    moving frames), instead of staying an ordinary bitmap whose texture the GPU's cache may drop and upload again at a
 *    later first draw; the same pixels
 *  - `aheadidle`: the art made ahead of focus waits until the screen is idle (no frame drawn for 250 ms), not only until
 *    no key has come for a moment, so its decodes and uploads never land on a frame that is still settling
 *  - `quietprep`: a title change's own preparation (its text laid out, its logo and picture decoded) runs on the quiet
 *    low-priority thread, so it never competes with the moving frames for the CPU
 *  - `noprewarm`: a title change does not lay out its text ahead (the block lays it out as it is built)
 *  - `nokeep`: the stage pictures made ahead are not held beyond the image cache's own share
 *  - `lazyframes`: the drawn-frame counter (DrawnFrames) listens only while a menu eases, not on every frame of Home
 *  - `aheadone`: one stage picture is made ahead (the most likely next title) instead of four
 *  - `settle140`: a 140 ms settle before a title change (batches 10-14), against the approved 180 ms
 *  - `aheadvert`: the pictures made ahead are the titles a Down and an Up land on (each row's remembered or first card),
 *    then Right and Left, ahead of everything else; the title on screen takes no picture slot (its picture is shown).
 *    Batch 16: a title without a stage picture takes no slot either (the four go to the nearest titles that have one,
 *    up to the second card each way), and once Home is still the round works through its titles back to back (one wait
 *    for stillness, then a fresh one only after a key or while a change plays), not one 350 ms wait per piece
 * Measurement only (they change the look; timing builds only, never defaults):
 *  - `diag-nopicfade`: a new stage picture appears at once (no cross-fade)
 *  - `diag-notextfade`: the hero blocks swap at once
 *  - `diag-nospot`: no footlight
 *  - `diag-cardsolid`: receded cards and the rows below at full strength (no offscreen pass for either)
 *  - `diag-noshadow`: the lifted card casts no shadows
 *  - `diag-picstatic`: the stage picture never changes (the first title's stays; none is made ahead or baked for a
 *    change): the text changes over a picture that is drawn but never swapped
 *  - `diag-noartback`: a card's designed fallback (FallbackArt) draws no backdrop where it shows neither its title nor
 *    its glyph, that is wherever the card has a picture set (the fills hidden under an opaque poster); the look changes
 *    while such a picture loads or fades in, and where one fails on a card that does not track failures (a Continue
 *    card's thumb)
 *  - `diag-nostage`: Home draws no stage backdrop at all (no picture, colour field or scrims): what the stage costs to
 *    draw
 * Batch 13:
 *  - `hwidle`: `hwpicture`'s one hardware copy, but only for pictures made ahead and only once Home is idle (no key for
 *    400 ms, no frame drawn for 250 ms); a key before a waiting copy puts it off to the next idle; a picture baked for a
 *    change keeps the ordinary path. The same pixels at rest and in the cross-fade
 *  - `perflog`: one line per piece of hero work on the log tag [HeroLog.TAG] (uptime start and end, thread), and the
 *    process's memory after each round of work made ahead (and on demand: [HeroLog.EXTRA_MEMORY])
 * Batch 14 (what a title change costs to draw; the same pixels at rest and in every fade frame):
 *  - `herolayer` (since part 30 the only path; the switch is gone): each fading hero block is a hardware layer while it
 *    fades (drawn once, then only composited at its alpha) instead of being drawn again into a fresh offscreen layer
 *    every frame (Auto with overlapping content)
 *  - `nounderlay`: the two opaque full-screen fills under Home's opaque stage are not drawn: the window background
 *    (after the first frame; the app's own Canvas fill covers it on every screen) and that Canvas fill while Home's
 *    stage covers the whole screen and no screen-to-screen fade is running
 * Batch 16:
 *  - `prepidle`: a picture made ahead is not handed to the GPU as it is decoded; once Home is idle (no key for 400 ms,
 *    no frame drawn for 250 ms) each kept ordinary picture gets its prepareToDraw (Android 9 queues its upload on the
 *    render thread), so the change draws that same bitmap from the GPU's cache. The same pixels. `hwidle` stays the
 *    other way (a hardware copy)
 *  - `fadeout`: a title without a stage picture lets the last picture fade out as it was drawn (its own request, its
 *    own tones); today the stage asks for that last picture again in the new title's tones, so it is fetched, decoded,
 *    baked and cross-faded on the change's frames only to fade out. Changes the fading picture's tint for those 320 ms
 *  - `diag-fieldsnap` (measurement only, changes the look): for a title without a picture, the last picture and the
 *    colour field swap at once instead of crossing over 320 ms (the stage's live layer is drawn once, not every frame)
 * Batch 17 (the default since batch 18, in every build; timing builds can turn it off):
 *  - `nofieldlayer`: the stage as before batch 17. By default, while a picture fades over the colour field (a title
 *    without a picture, either way), the field and the live scrims (while they fade) are each a hardware layer of their
 *    own, drawn once per title and composited per frame (the scrims at their alpha), instead of the whole stage drawn
 *    again into one offscreen layer every frame; once the field shows alone the stage is one cached layer, as before.
 *    The same pixels in every frame (the TV: India at rest byte for byte)
 * Part 34c (the default in every build; timing builds turn it off with `snapshotflow`, for an A/B):
 *  - Home's and the shared components' flows of snapshot state (snapshotChanges) are woken only by changes to what
 *    they read, and their busy lists (a row's tiles, the light's beams and pools, the stage's slots) are each one
 *    state (SnapshotList); with `snapshotflow`, Compose's own snapshotFlow and SnapshotStateList as before, which wake
 *    every flow on a change to any state any flow has read, or to any SnapshotStateList. The same values, sent in
 *    the same frames
 * Part 34d (timing builds only, off by default):
 *  - `edgekeys`: a direction's press that nothing in the app took (no card that way: a row's end or start) is taken by
 *    the activity while the Compose view has the window's focus, so the window does not search its Views for one to
 *    focus (there is none: every focusable is inside Compose) ([EdgeKeys]). The same focus
 *  - `railmoves`: Up and Down on Home's rail straight to the card a move into the next row lands on (its row entry's
 *    target, the card the focus search and the row's entry pick), with no focus search, while that row is composed and
 *    no earlier press is on its way; else as before. With `rowmoves` (Left and Right) Home's moves make no focus search.
 *    The same focus
 *  - `textahead`: the stage's words for the nearest titles made ahead (the cards a move brings next) laid out ahead in
 *    a still moment, on the main thread, as the stage last laid out its own ([StageText]), so the change that shows
 *    one finds them laid out. Nothing drawn changes
 * Part 34 (timing builds only, off by default):
 *  - `rnlayer` (Android 9 only): the app's process exempted from the hidden-API checks before the first Compose layer
 *    is made, so Compose draws its graphics layers with RenderNode instead of a View each (ViewLayer); with it, or
 *    with `layerlog` alone (nothing else changes), SnacksFrames says once which layers Compose made
 *    ([RenderNodeLayers]). Launch fresh for each arm: the layer kind is decided once per process.
 * Part 33 (timing builds only, off by default; neither is frame-identical to the default):
 *  - `litskip`: the lit card's report reaches the light only when what the light rests on changes (its card, row,
 *    showing, colour, or resting place), not every frame its card is laid out.
 *  - `directmotion`: a card's recede, lift and own scale retargeted straight from the focus callbacks (its own, its
 *    row's) instead of by its row's watcher on the next snapshot notification.
 *  - `keyprof`: a sampled method trace ([KeyProf]) from Home's first D-pad key, 15 s or until Back, into the app's
 *    external files (keys.trace). Nothing else changes.
 * Part 31 (timing builds only, off by default):
 *  - `rowmoves`: a row of cards takes Left and Right itself: focus straight to the card beside, when it is laid out, with
 *    no two-dimensional focus search (anything else goes to the usual search). The same focus, for the A/B
 * Part 31 (the default in every build; timing builds can turn it off):
 *  - `nokeyup`: a direction's release that nothing in the app takes goes on to the window's handling of an unhandled key,
 *    as before part 31. By default the activity takes it (nothing acts on these releases)
 * Part 30 (the default in every build; timing builds can turn each off, to A/B them apart):
 *  - `nocardlayer`: a card below full strength (receded, or on its way) drawn as before part 30. By default, while it
 *    casts no shadow, it is a hardware layer of its own, drawn once and composited at its alpha, instead of a fresh
 *    offscreen pass every frame it is drawn (Auto); a lifted card keeps Auto. The same pixels
 *  - `nopeeklayer`: a row below the current one at .5 drawn as before part 30. By default, while it is below the current
 *    row, it is a hardware layer of its own (as `nocardlayer` describes); the row focus has just come into keeps Auto.
 *    The same pixels
 * Batch 19 (each off by default, to A/B by change window; since part 6 `keepcontrols` is the default in every build,
 * and timing builds turn it off with `nokeepcontrols`):
 *  - `keepcontrols`: the player's controls stay composed once shown (unseen at alpha 0, out of focus's reach while
 *    hidden; the same fade and rise), and their four menus are built once per playback while the controls are hidden,
 *    instead of the controls leaving at each hide and the menus being built 300 ms into each show
 *  - `keepback`: the screen under the one on top stays composed (unseen, unplaced), so Back shows it without building
 *    it again; it is told it shows again (its entry work: focus, reload) as before
 *  - `tabahead`: the Movies, TV Shows and Music grids (and Music's other section) are composed ahead, unplaced, while
 *    their tab is not shown, on the pages fetched ahead; choosing the tab opens it on that page at once and moves that
 *    composition into place (without it, a tab asks for its page as it opens, as in bench18)
 *  - `keephome`: Home's stage (the hero, the rail of rows, its picture and footlight) stays composed while a tab shows
 *    (measured, not placed); Back from the tab to Home moves it into place instead of building it again
 *  - `noprefetch` (bench only, to reach the slow path): nothing is made ready ahead for the tabs (their first pages and
 *    posters) or a person's page (asked for as its cast card is clicked): each loads as it opens, behind its spinner
 *    (shown after 300 ms, fading in)
 */
/**
 * Timing builds' `keyprof`: a sampled method trace (ART's, every 500 µs, a 16 MB buffer) from the first D-pad key pressed
 * while Home is up, until 15 s later or Back, written to the app's external files dir as keys.trace (adb pull it from
 * /sdcard/Android/data/<package>/files). Once per launch. Off everywhere else; nothing else changes.
 */
object KeyProf {
    /** Whether Home is up (HomeScreen keeps it). */
    @Volatile var onHome = false
    private var started = false
    private var ended = false
    private val stopLater = Runnable { stop() }

    /** Every key the activity sees, first thing. */
    fun key(context: android.content.Context, event: KeyEvent) {
        if (!PerfSwitches.keyProf || ended || event.action != KeyEvent.ACTION_DOWN) return
        if (started) {
            if (event.keyCode == KeyEvent.KEYCODE_BACK) stop()
            return
        }
        val direction = event.keyCode == KeyEvent.KEYCODE_DPAD_UP || event.keyCode == KeyEvent.KEYCODE_DPAD_DOWN ||
            event.keyCode == KeyEvent.KEYCODE_DPAD_LEFT || event.keyCode == KeyEvent.KEYCODE_DPAD_RIGHT
        if (!onHome || !direction) return
        val file = File(context.getExternalFilesDir(null) ?: return, "keys.trace")
        try {
            android.os.Debug.startMethodTracingSampling(file.absolutePath, 16 * 1024 * 1024, 500)
            started = true
            Log.i(FrameLog.TAG, "keyprof: tracing to ${file.absolutePath} (15 s, or until Back)")
            Handler(android.os.Looper.getMainLooper()).postDelayed(stopLater, 15_000)
        } catch (error: RuntimeException) {
            ended = true
            Log.w(FrameLog.TAG, "keyprof: could not start (${error.message})")
        }
    }

    private fun stop() {
        if (!started || ended) return
        ended = true
        try {
            android.os.Debug.stopMethodTracing()
            Log.i(FrameLog.TAG, "keyprof: trace written")
        } catch (error: RuntimeException) {
            Log.w(FrameLog.TAG, "keyprof: could not stop (${error.message})")
        }
    }
}

object PerfSwitches {
    const val EXTRA = "perf"

    // Each switch reads false in release builds (BuildConfig.PERF is a constant there, so R8 folds the checks away).
    @Volatile private var set = emptySet<String>()
    val art960 get() = BuildConfig.PERF && "art960" in set
    val noFade get() = BuildConfig.PERF && "nofade" in set
    val noShadow get() = BuildConfig.PERF && "noshadow" in set
    val noScrim get() = BuildConfig.PERF && "noscrim" in set
    val noArt get() = BuildConfig.PERF && "noart" in set
    val noHardware get() = BuildConfig.PERF && "nohw" in set
    val noBake get() = BuildConfig.PERF && "nobake" in set
    val raise0 get() = BuildConfig.PERF && "raise0" in set
    val noPeek get() = BuildConfig.PERF && "nopeek" in set
    val noFoot get() = BuildConfig.PERF && "nofoot" in set
    val noRailFade get() = BuildConfig.PERF && "norailfade" in set
    val railBands get() = BuildConfig.PERF && "railbands" in set
    val noHero get() = BuildConfig.PERF && "nohero" in set
    val noAhead get() = BuildConfig.PERF && "noahead" in set
    val artSettle get() = BuildConfig.PERF && "artsettle" in set
    val artAfter get() = BuildConfig.PERF && "artafter" in set
    val art5 get() = BuildConfig.PERF && "art5" in set
    val artOpaque get() = BuildConfig.PERF && "artopaque" in set
    val hwPicture get() = BuildConfig.PERF && "hwpicture" in set
    val aheadIdle get() = BuildConfig.PERF && "aheadidle" in set
    val quietPrep get() = BuildConfig.PERF && "quietprep" in set
    val noPrewarm get() = BuildConfig.PERF && "noprewarm" in set
    val noKeep get() = BuildConfig.PERF && "nokeep" in set
    /** No focus ledger on the screens (KeptFocus): to measure what the focus keeper costs. */
    val noKeeper get() = BuildConfig.PERF && "nokeeper" in set
    /** Part 11's focus keeper (a ledger node and requester on every focusable, the press guard and focus callback apart): to compare. */
    val oldKeeper get() = BuildConfig.PERF && "oldkeeper" in set
    /** A focus restore asks once (part 8), not for up to six frames: to compare what the retries cost on Back. */
    val oneRequest get() = BuildConfig.PERF && "onerequest" in set
    /** Home built again shows its rows one by one (part 14), not those it showed before at once: to compare. */
    val rowsOneByOne get() = BuildConfig.PERF && "rowsonebyone" in set
    /** Home built again shows every row it showed around where focus returns at once (part 16), not only those on screen: to compare. */
    val rowsAll get() = BuildConfig.PERF && "rowsall" in set
    val lazyFrames get() = BuildConfig.PERF && "lazyframes" in set
    val aheadOne get() = BuildConfig.PERF && "aheadone" in set
    val settle140 get() = BuildConfig.PERF && "settle140" in set
    val aheadVert get() = BuildConfig.PERF && "aheadvert" in set

    // Measurement only (batch 15): each takes one drawn element out of a change to find the GPU's cost. They change the
    // look; timing builds only, never a default.
    val diagNoPicFade get() = BuildConfig.PERF && "diag-nopicfade" in set
    val diagNoTextFade get() = BuildConfig.PERF && "diag-notextfade" in set
    val diagNoSpot get() = BuildConfig.PERF && "diag-nospot" in set
    val diagCardSolid get() = BuildConfig.PERF && "diag-cardsolid" in set
    val diagNoShadow get() = BuildConfig.PERF && "diag-noshadow" in set
    val diagPicStatic get() = BuildConfig.PERF && "diag-picstatic" in set
    val diagNoArtBack get() = BuildConfig.PERF && "diag-noartback" in set
    val diagNoStage get() = BuildConfig.PERF && "diag-nostage" in set
    val hwIdle get() = BuildConfig.PERF && "hwidle" in set
    val perfLog get() = BuildConfig.PERF && "perflog" in set
    val noUnderlay get() = BuildConfig.PERF && "nounderlay" in set
    val prepIdle get() = BuildConfig.PERF && "prepidle" in set
    val fadeOut get() = BuildConfig.PERF && "fadeout" in set
    val diagFieldSnap get() = BuildConfig.PERF && "diag-fieldsnap" in set
    // Rows and grids keep their next cards ready (NearPrefetch) in every build; timing builds go back to Compose's own
    // prefetch with `nonear`, for an A/B.
    val noNear get() = BuildConfig.PERF && "nonear" in set
    // The default in every build (release included); timing builds turn it off with `nofieldlayer` for an A/B.
    val fieldLayer get() = !(BuildConfig.PERF && "nofieldlayer" in set)
    // The defaults in every build (release included) since part 30; timing builds turn each off for an A/B.
    val cardLayer get() = !(BuildConfig.PERF && "nocardlayer" in set)
    val peekLayer get() = !(BuildConfig.PERF && "nopeeklayer" in set)
    val rowMoves get() = BuildConfig.PERF && "rowmoves" in set
    val keyUp get() = !(BuildConfig.PERF && "nokeyup" in set)
    val litSkip get() = BuildConfig.PERF && "litskip" in set
    val directMotion get() = BuildConfig.PERF && "directmotion" in set
    val keyProf get() = BuildConfig.PERF && "keyprof" in set
    val rnLayer get() = BuildConfig.PERF && "rnlayer" in set
    val layerLog get() = BuildConfig.PERF && "layerlog" in set
    val edgeKeys get() = BuildConfig.PERF && "edgekeys" in set
    val railMoves get() = BuildConfig.PERF && "railmoves" in set
    val textAhead get() = BuildConfig.PERF && "textahead" in set
    // The default in every build since part 34c; timing builds go back to Compose's own with `snapshotflow`.
    val composeFlows get() = BuildConfig.PERF && "snapshotflow" in set
    // The default in every build since batch 19 part 6; timing builds turn it off with `nokeepcontrols`.
    val keepControls get() = !(BuildConfig.PERF && "nokeepcontrols" in set)
    // Timing builds only (`plaintext`), for an A/B of CutText's cost: every cut text drawn by the platform's own Text and
    // ellipsis again, as before CutText (its stray-space and clipped endings back).
    val plainText get() = BuildConfig.PERF && "plaintext" in set
    // Timing builds only, to compare what was taken out of the frames a page is built in: the initials circle sized by
    // a BoxWithConstraints again (`boxinitials`); a grid's cards each with their own requester, effect and focus callback
    // again (`gridrequesters`); a card's art backdrop in a BoxWithConstraints again, under a picture too (`boxart`).
    val boxInitials get() = BuildConfig.PERF && "boxinitials" in set
    val gridRequesters get() = BuildConfig.PERF && "gridrequesters" in set
    val boxArt get() = BuildConfig.PERF && "boxart" in set
    // Off by default again since part 7 (timing builds: `keephome`).
    val keepHome get() = BuildConfig.PERF && "keephome" in set
    // Off by default (to make it the default: `!(BuildConfig.PERF && "nokeepback" in set)`, as the two above).
    val keepBack get() = BuildConfig.PERF && "keepback" in set
    val tabAhead get() = BuildConfig.PERF && "tabahead" in set
    val noPrefetch get() = BuildConfig.PERF && "noprefetch" in set

    fun apply(enabled: Boolean, value: String?) {
        if (!enabled) return
        set = value?.split(',')?.map { it.trim() }?.filter { it.isNotEmpty() }?.toSet().orEmpty()
        if (set.isNotEmpty()) Log.i(FrameLog.TAG, "perf switches: ${set.sorted().joinToString(",")}")
    }
}

/**
 * Timing builds with `perflog` only: one logcat line per piece of the hero's work, on its own tag, with
 * SystemClock.uptimeMillis at its start and end (the clock the frame stats use, in ms) and the thread it ran on:
 *   SnacksHero <what> <detail> start=<ms> end=<ms> took=<ms> thread=<name>
 * and the process's memory (with what the hero's own stores hold) after each round of work made ahead, or on demand
 * (`am start ... --ez perfmem true` to the running app).
 */
object HeroLog {
    const val TAG = "SnacksHero"
    const val EXTRA_MEMORY = "perfmem"

    val on: Boolean get() = PerfSwitches.perfLog

    fun now(): Long = SystemClock.uptimeMillis()

    /** A piece of work that ran from [start] to [end]. */
    fun span(what: String, detail: Any?, start: Long, end: Long = now()) {
        if (!on) return
        Log.i(TAG, "$what ${detail ?: "-"} start=$start end=$end took=${end - start} thread=${Thread.currentThread().name}")
    }

    /** A moment (a round of work starting, a change being dropped). */
    fun mark(what: String, detail: Any?) {
        if (!on) return
        val at = now()
        Log.i(TAG, "$what ${detail ?: "-"} start=$at end=$at took=0 thread=${Thread.currentThread().name}")
    }

    /** [block], logged as one span. */
    inline fun <T> timed(what: String, detail: Any?, block: () -> T): T {
        if (!on) return block()
        val start = now()
        try {
            return block()
        } finally {
            span(what, detail, start)
        }
    }

    /** The process's memory and the hero's stores, in one line (off the main thread: reading it takes a moment). */
    fun memory(context: android.content.Context, reason: String, force: Boolean = false) {
        if (!force && !on) return
        if (!BuildConfig.PERF) return
        Thread({
            runCatching {
                val info = android.os.Debug.MemoryInfo()
                android.os.Debug.getMemoryInfo(info)
                fun stat(name: String) = info.getMemoryStat(name) ?: "?"
                val runtime = Runtime.getRuntime()
                val (logos, logoBytes) = com.snacks.player.tv.ui.home.HeroLogos.stats()
                val (pictures, pictureBytes, hardware) = com.snacks.player.tv.ui.home.StagePictures.stats()
                val cache = coil.Coil.imageLoader(context).memoryCache
                Log.i(
                    TAG,
                    "memory $reason at=${now()} pssKb=${info.totalPss} javaKb=${stat("summary.java-heap")} nativeKb=${stat("summary.native-heap")} " +
                        "graphicsKb=${stat("summary.graphics")} codeKb=${stat("summary.code")} stackKb=${stat("summary.stack")} otherKb=${stat("summary.private-other")} " +
                        "javaUsedKb=${(runtime.totalMemory() - runtime.freeMemory()) / 1024} nativeAllocKb=${android.os.Debug.getNativeHeapAllocatedSize() / 1024} " +
                        "heroLogos=$logos/${logoBytes / 1024}Kb stagePictures=$pictures/${pictureBytes / 1024}Kb(hardware $hardware) " +
                        "imageCacheKb=${(cache?.size ?: 0) / 1024}/${(cache?.maxSize ?: 0) / 1024}",
                )
            }
        }, "hero-memory").start()
    }
}

/**
 * Frames the window has actually finished drawing (the render thread's frame-complete report), counted in every build.
 * An ease that must show its steps ([com.snacks.player.tv.ui.easeFrames] with `drawn`) moves on only once its last step
 * has reached a finished frame, so a slow stretch never swallows a step. [live] is false where nothing reports (tests):
 * there the frame clock alone paces the ease.
 */
object DrawnFrames {
    @Volatile var count = 0L
        private set
    @Volatile var live = false
        internal set

    private var window: android.view.Window? = null
    private var handler: Handler? = null
    private var listening = false
    private var holds = 0
    private val listener = android.view.Window.OnFrameMetricsAvailableListener { _, _, _ -> finished() }

    fun attach(activity: Activity) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.N) return
        // The activity made again in the same process (opened again after Exit, a configuration change): the count
        // follows its new window (it stayed on the old one, which reports nothing any more, so eases waited out their
        // steps and the stage took a busy screen for an idle one). One thread for the life of the process.
        listen(false)
        window = activity.window
        if (handler == null) handler = Handler(HandlerThread("drawn-frames").apply { start() }.looper)
        listen(true)
    }

    /** The activity of [attach] goes: nothing reports until the next one comes ([live] false meanwhile). */
    fun detach(activity: Activity) {
        if (window !== activity.window) return
        listen(false)
        window = null
    }

    /** (Timing builds, `lazyframes`:) once the launch's switches are read, it listens only while an ease holds it. */
    fun settle() {
        if (PerfSwitches.lazyFrames && holds == 0) listen(false)
    }

    /** An ease that steps per drawn frame starts ([hold]) and ends ([release]); only `lazyframes` listens on demand. */
    fun hold() {
        if (!PerfSwitches.lazyFrames) return
        holds++
        listen(true)
    }

    fun release() {
        if (!PerfSwitches.lazyFrames) return
        holds = maxOf(0, holds - 1)
        if (holds == 0) listen(false)
    }

    private fun listen(on: Boolean) {
        val target = window ?: return
        if (on == listening) return
        if (on) target.addOnFrameMetricsAvailableListener(listener, handler) else runCatching { target.removeOnFrameMetricsAvailableListener(listener) }
        listening = on
        live = on
    }

    /** A frame has been finished. */
    internal fun finished() {
        count++
    }
}

/**
 * Debug and benchmark builds only: every frame over 33 ms is written to `frames.txt` in the app's external files
 * (readable over adb on the TV without a debuggable build) and to logcat, with its phases (FrameMetrics, ms) and the
 * time since the last key, so a slow frame can be tied to the move that caused it.
 */
object FrameLog {
    const val TAG = "SnacksFrames"
    private const val SLOW_NS = 33_000_000L
    private var logThread: HandlerThread? = null

    @Volatile private var lastKeyAt = 0L
    @Volatile private var lastKey = ""
    @Volatile private var lastFocus = ""

    /** A key went down (MainActivity.dispatchKeyEvent). */
    fun key(event: KeyEvent) {
        if (!BuildConfig.PERF || event.action != KeyEvent.ACTION_DOWN) return
        lastKeyAt = event.eventTime
        lastKey = KeyEvent.keyCodeToString(event.keyCode).removePrefix("KEYCODE_")
    }

    /** The focused element's label (debug builds, from DebugFocus). */
    fun focus(label: String) {
        if (BuildConfig.PERF && label.isNotEmpty()) lastFocus = label
    }

    fun attach(activity: Activity) {
        if (!BuildConfig.PERF || Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return
        val file = File(activity.getExternalFilesDir(null) ?: activity.filesDir, "frames.txt")
        runCatching { file.writeText("") }
        // One thread for the life of the process (the activity may be made again in it).
        val thread = logThread ?: HandlerThread("frame-log").apply { start() }.also { logThread = it }
        activity.window.addOnFrameMetricsAvailableListener({ _, metrics, _ ->
            val total = metrics.getMetric(FrameMetrics.TOTAL_DURATION)
            if (total < SLOW_NS) return@addOnFrameMetricsAvailableListener
            fun ms(id: Int) = metrics.getMetric(id) / 1_000_000.0
            val vsyncMs = metrics.getMetric(FrameMetrics.INTENDED_VSYNC_TIMESTAMP) / 1_000_000
            val sinceKey = if (lastKeyAt == 0L) -1 else vsyncMs - lastKeyAt
            val line = String.format(
                java.util.Locale.ROOT,
                "%d %.1f total | delay %.1f input %.1f anim %.1f layout %.1f draw %.1f sync %.1f issue %.1f swap %.1f | %d ms after %s%s%s",
                vsyncMs, total / 1_000_000.0,
                ms(FrameMetrics.UNKNOWN_DELAY_DURATION), ms(FrameMetrics.INPUT_HANDLING_DURATION), ms(FrameMetrics.ANIMATION_DURATION),
                ms(FrameMetrics.LAYOUT_MEASURE_DURATION), ms(FrameMetrics.DRAW_DURATION), ms(FrameMetrics.SYNC_DURATION),
                ms(FrameMetrics.COMMAND_ISSUE_DURATION), ms(FrameMetrics.SWAP_BUFFERS_DURATION),
                sinceKey, lastKey, if (lastFocus.isNotEmpty()) " ($lastFocus)" else "",
                if (metrics.getMetric(FrameMetrics.FIRST_DRAW_FRAME) == 1L) " first" else "",
            )
            Log.i(TAG, line)
            runCatching { file.appendText(line + "\n") }
        }, Handler(thread.looper))
    }
}
