package com.snacks.player.tv.playback

import android.os.SystemClock
import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.audio.TeeAudioProcessor
import java.nio.ByteBuffer
import kotlin.math.PI
import kotlin.math.cos
import kotlin.math.log10
import kotlin.math.sin
import kotlin.math.sqrt

/**
 * The music player's sound for Now Playing's visuals: a [TeeAudioProcessor]'s sink (PlayerFactory, music only) that keeps the
 * newest second of the decoded PCM, mixed to mono, for [MusicSpectrum] to analyse on the visuals' own thread. It runs on the
 * playback thread: nothing is allocated per buffer, and while no visual shows ([active] false) it returns at once. The tee
 * passes the sound on untouched, before the player's volume; bitstream (passthrough) audio never reaches a tee, so the
 * visuals idle then. It also keeps the music's clock (PlayerFactory's sink reports [presenting] and [heard]): [delayFrames]
 * says how far behind its newest sample the sound being heard is, so the visuals analyse what is heard.
 */
@OptIn(UnstableApi::class)
class MusicTap : TeeAudioProcessor.AudioBufferSink {

    /** Whether a visual is showing (else every buffer is ignored at once). */
    @Volatile var active = false

    @Volatile var sampleRate = 44_100
        private set

    @Volatile private var channels = 2
    @Volatile private var encoding = C.ENCODING_PCM_16BIT
    private val ring = FloatArray(RING)
    @Volatile private var written = 0L
    @Volatile private var lastWriteAt = 0L
    // The clock: the media time of the buffer the sink is taking, of the ring's end, and the one heard at [heardAt].
    @Volatile private var pendingUs = UNKNOWN
    @Volatile private var endUs = UNKNOWN
    @Volatile private var heardUs = UNKNOWN
    @Volatile private var heardAt = 0L

    /** The sink is taking a buffer that starts at media time [presentationTimeUs] (the tee sees it next). */
    fun presenting(presentationTimeUs: Long) {
        pendingUs = presentationTimeUs
    }

    /** The sink is playing media time [positionUs] out now (Long.MIN_VALUE: it can't say yet). */
    fun heard(positionUs: Long) {
        if (positionUs == Long.MIN_VALUE || positionUs == C.TIME_UNSET) return
        heardUs = positionUs
        heardAt = SystemClock.elapsedRealtimeNanos()
    }

    /**
     * How many frames behind the ring's newest one the sound being heard now is, [LOOK_AHEAD_US] sooner (the picture's own
     * way to the screen, and the analyser's smoothing): the delay for [latest]. Before the clock is known, a fixed guess.
     */
    fun delayFrames(): Int {
        val end = endUs
        val heard = heardUs
        if (end == UNKNOWN || heard == UNKNOWN) return (sampleRate * FALLBACK_DELAY_US / 1_000_000L).toInt()
        val now = heard + (SystemClock.elapsedRealtimeNanos() - heardAt) / 1000 + LOOK_AHEAD_US
        return ((end - now) * sampleRate / 1_000_000L).toInt().coerceIn(0, RING / 2)
    }

    override fun flush(sampleRateHz: Int, channelCount: Int, encoding: Int) {
        // A seek or a new format: the clock starts again with the next buffers.
        pendingUs = UNKNOWN
        endUs = UNKNOWN
        heardUs = UNKNOWN
        if (sampleRateHz > 0) sampleRate = sampleRateHz
        channels = channelCount.coerceAtLeast(1)
        this.encoding = encoding
    }

    override fun handleBuffer(buffer: ByteBuffer) {
        if (!active) return
        val bytes = when (encoding) {
            C.ENCODING_PCM_16BIT -> 2
            C.ENCODING_PCM_FLOAT, C.ENCODING_PCM_32BIT -> 4
            C.ENCODING_PCM_24BIT -> 3
            else -> return
        }
        val frame = bytes * channels
        var at = buffer.position()
        val end = buffer.limit()
        var w = written
        while (at + frame <= end) {
            var sum = 0f
            for (c in 0 until channels) sum += sampleAt(buffer, at + c * bytes)
            ring[(w and MASK).toInt()] = sum / channels
            w++
            at += frame
        }
        val frames = w - written
        written = w
        lastWriteAt = SystemClock.elapsedRealtime()
        val start = if (pendingUs != UNKNOWN) pendingUs else endUs
        pendingUs = UNKNOWN
        if (start != UNKNOWN) endUs = start + frames * 1_000_000L / sampleRate
    }

    private fun sampleAt(buffer: ByteBuffer, index: Int): Float = when (encoding) {
        C.ENCODING_PCM_16BIT -> buffer.getShort(index) / 32768f
        C.ENCODING_PCM_FLOAT -> buffer.getFloat(index)
        C.ENCODING_PCM_32BIT -> buffer.getInt(index) / 2147483648f
        else -> {
            // 24-bit little-endian, signed.
            val value = (buffer.get(index).toInt() and 0xFF) or ((buffer.get(index + 1).toInt() and 0xFF) shl 8) or (buffer.get(index + 2).toInt() shl 16)
            value / 8388608f
        }
    }

    /**
     * The newest [out].size samples, [delayFrames] behind the newest one written (the sink's own buffering ahead of the
     * speakers), into [out]. Silence (zeros, false) before there is that much sound, or when none has come for a while
     * (paused, stopped, a bitstream track).
     */
    fun latest(out: FloatArray, delayFrames: Int): Boolean {
        val end = written - delayFrames.coerceAtLeast(0)
        if (end < out.size || SystemClock.elapsedRealtime() - lastWriteAt > QUIET_MS) {
            out.fill(0f)
            return false
        }
        val start = end - out.size
        for (i in out.indices) out[i] = ring[((start + i) and MASK).toInt()]
        return true
    }

    private companion object {
        const val RING = 1 shl 16
        const val MASK = (RING - 1).toLong()
        const val QUIET_MS = 400L
        const val UNKNOWN = Long.MIN_VALUE
        /** Before the clock is known: about a sink's buffer and a TV's output. */
        const val FALLBACK_DELAY_US = 300_000L
        /** Two display frames (the picture's way to the screen) and the analyser's smoothing. */
        const val LOOK_AHEAD_US = 60_000L
    }
}

/**
 * What the desktop's Web Audio AnalyserNode gives the visuals (getByteFrequencyData), for a window of samples: a Blackman
 * window, a [size]-point FFT, magnitudes over [size], smoothed over time ([smoothing]), in decibels mapped from
 * [minDb]..[maxDb] to 0..255. One per visuals thread; nothing allocated per frame. Pure: unit-tested.
 */
class MusicSpectrum(val size: Int = 2048, private val smoothing: Float = 0.7f, private val minDb: Float = -100f, private val maxDb: Float = -30f) {
    init {
        require(size >= 2 && size and (size - 1) == 0) { "size must be a power of two" }
    }

    /** The bins (size / 2), 0..255, after the last [analyse]. */
    val bytes = IntArray(size / 2)

    private val window = FloatArray(size) { n ->
        val a = 2 * PI * n / size
        (0.42 - 0.5 * cos(a) + 0.08 * cos(2 * a)).toFloat()
    }
    private val re = FloatArray(size)
    private val im = FloatArray(size)
    private val smoothed = FloatArray(size / 2)
    private val cosTable = FloatArray(size / 2) { cos(2 * PI * it / size).toFloat() }
    private val sinTable = FloatArray(size / 2) { sin(2 * PI * it / size).toFloat() }
    private val reversed = IntArray(size).also { table ->
        val bits = Integer.numberOfTrailingZeros(size)
        for (i in 0 until size) table[i] = Integer.reverse(i) ushr (32 - bits)
    }

    fun analyse(samples: FloatArray) {
        for (i in 0 until size) {
            val j = reversed[i]
            re[j] = samples[i] * window[i]
            im[j] = 0f
        }
        var half = 1
        while (half < size) {
            val step = size / (half * 2)
            var start = 0
            while (start < size) {
                for (k in 0 until half) {
                    val wr = cosTable[k * step]
                    val wi = -sinTable[k * step]
                    val a = start + k
                    val b = a + half
                    val tr = re[b] * wr - im[b] * wi
                    val ti = re[b] * wi + im[b] * wr
                    re[b] = re[a] - tr
                    im[b] = im[a] - ti
                    re[a] += tr
                    im[a] += ti
                }
                start += half * 2
            }
            half *= 2
        }
        val range = maxDb - minDb
        for (k in 0 until size / 2) {
            val magnitude = sqrt(re[k] * re[k] + im[k] * im[k]) / size
            smoothed[k] = smoothing * smoothed[k] + (1 - smoothing) * magnitude
            val db = if (smoothed[k] > 0f) 20f * log10(smoothed[k]) else -1000f
            bytes[k] = (255f * (db - minDb) / range).toInt().coerceIn(0, 255)
        }
    }
}
