package com.snacks.player.tv.playback

import android.content.Context
import android.net.Uri
import androidx.annotation.OptIn
import androidx.media3.common.AudioAttributes
import androidx.media3.common.C
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.DefaultHttpDataSource
import androidx.media3.datasource.HttpDataSource
import androidx.media3.datasource.ResolvingDataSource
import androidx.media3.exoplayer.DefaultLoadControl
import androidx.media3.exoplayer.DefaultRenderersFactory
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory
import androidx.media3.exoplayer.upstream.DefaultLoadErrorHandlingPolicy
import androidx.media3.exoplayer.upstream.LoadErrorHandlingPolicy
import com.snacks.player.tv.auth.DeviceIdentity

/**
 * Builds the ExoPlayer every playback uses:
 * - every request to the Snacks server carries the current access token (playlists, segments and the Direct Play file
 *   require it); nothing goes to another origin with it;
 * - a 30 s read timeout (the server holds a segment that is being made for ~20 s before answering 503);
 * - 503 `capacity` is retried after its Retry-After instead of dropping the variant;
 * - a buffer bounded in bytes (Fire TV sticks and TVs have small Java heaps);
 * - volume 0 when the debug `mute` launch extra is set, before anything is prepared.
 */
@OptIn(UnstableApi::class)
object PlayerFactory {

    /**
     * The player. [audioTap] (music only): a TeeAudioProcessor in its audio sink hands the decoded sound to Now Playing's
     * visuals (MusicTap), passing it on untouched; video players have none.
     */
    fun create(context: Context, serverBase: String, token: () -> String?, audioTap: MusicTap? = null): ExoPlayer {
        val origin = Uri.parse(serverBase)
        val http = DefaultHttpDataSource.Factory()
            .setConnectTimeoutMs(10_000)
            .setReadTimeoutMs(30_000)
            .setAllowCrossProtocolRedirects(false)
            .setUserAgent(DeviceIdentity.userAgent())
        val authorized = ResolvingDataSource.Factory(http) { spec ->
            val bearer = token()
            if (bearer != null && sameOrigin(spec.uri, origin)) spec.withAdditionalHeaders(mapOf("Authorization" to "Bearer $bearer")) else spec
        }
        val sources = DefaultMediaSourceFactory(authorized).setLoadErrorHandlingPolicy(SessionLoadErrorPolicy())
        val load = SessionLoadControl(targetBufferBytes(Runtime.getRuntime().maxMemory()))
        val renderers = (if (audioTap == null) DefaultRenderersFactory(context) else TappedRenderersFactory(context, audioTap)).setEnableDecoderFallback(true)
        // The server's ladder mixes codecs (HEVC at 1080, H.264 below it, the Original in its own codec): Auto may adapt
        // across them (Media3 keeps to one codec by default).
        val selector = androidx.media3.exoplayer.trackselection.DefaultTrackSelector(context).apply {
            setParameters(buildUponParameters().setAllowVideoMixedMimeTypeAdaptiveness(true))
        }
        val player = ExoPlayer.Builder(context, renderers)
            .setTrackSelector(selector)
            .setMediaSourceFactory(sources)
            .setLoadControl(load)
            .setAudioAttributes(
                AudioAttributes.Builder().setUsage(C.USAGE_MEDIA).setContentType(C.AUDIO_CONTENT_TYPE_MOVIE).build(),
                true,
            )
            .setHandleAudioBecomingNoisy(true)
            .build()
        if (PlaybackFlags.muted) player.volume = 0f
        return player
    }

    /**
     * Whether to load on although the buffer is at its byte target: only while less than a playback start's worth is
     * buffered ([STARVED_US]). Media3 counts the buffer by its least-buffered track, and loads that track first, so this is
     * the new audio rendition after an audio switch on a 4K stream, whose video segments (≈20 MB each) fill the byte
     * target by themselves: without it the player waited forever ("Playback stuck buffering and not loading").
     */
    fun keepsLoading(targetSays: Boolean, bufferedDurationUs: Long): Boolean = targetSays || bufferedDurationUs < STARVED_US

    /** A playback start after a rebuffer (the load control's own threshold): below it, a byte target never stops loading. */
    const val STARVED_US = 3_000_000L

    /** A quarter of the heap, between 16 and 64 MB: the media buffer lives in the Java heap. */
    fun targetBufferBytes(maxHeapBytes: Long): Int {
        val quarter = maxHeapBytes / 4
        return quarter.coerceIn(16L * 1024 * 1024, 64L * 1024 * 1024).toInt()
    }

    private fun sameOrigin(uri: Uri, origin: Uri): Boolean =
        uri.scheme.equals(origin.scheme, ignoreCase = true) &&
            uri.host.equals(origin.host, ignoreCase = true) &&
            portOf(uri) == portOf(origin)

    private fun portOf(uri: Uri): Int = if (uri.port != -1) uri.port else if (uri.scheme.equals("https", true)) 443 else 80
}

/**
 * The server answers `503 capacity` + Retry-After while a segment is still being made, and never 404/410 while the session
 * lives: such a load is retried on the same variant after the server's hint. A 401/403/404/410/422 is final at once.
 */
@OptIn(UnstableApi::class)
class SessionLoadErrorPolicy : DefaultLoadErrorHandlingPolicy(MAX_RETRIES) {

    override fun getRetryDelayMsFor(loadErrorInfo: LoadErrorHandlingPolicy.LoadErrorInfo): Long {
        val error = loadErrorInfo.exception
        if (error is HttpDataSource.InvalidResponseCodeException) {
            // HttpURLConnection keeps the server's header spelling, and a null key for the status line.
            @Suppress("UNCHECKED_CAST")
            when (val decision = LoadRetry.decide(error.responseCode, error.headerFields as Map<String?, List<String>?>)) {
                is LoadRetry.After -> return decision.delayMs
                LoadRetry.Fail -> return C.TIME_UNSET
                LoadRetry.Default -> Unit
            }
        }
        return super.getRetryDelayMsFor(loadErrorInfo)
    }

    override fun getFallbackSelectionFor(
        fallbackOptions: LoadErrorHandlingPolicy.FallbackOptions,
        loadErrorInfo: LoadErrorHandlingPolicy.LoadErrorInfo,
    ): LoadErrorHandlingPolicy.FallbackSelection? {
        val error = loadErrorInfo.exception
        if (error is HttpDataSource.InvalidResponseCodeException && error.responseCode == 503) return null
        return super.getFallbackSelectionFor(fallbackOptions, loadErrorInfo)
    }

    private companion object {
        const val MAX_RETRIES = 12
    }
}

/**
 * The player's buffer: 15–40 s, playback from 1.5 s (3 s after a rebuffer), bounded in bytes (a quarter of the heap) — and
 * never starved by that bound ([PlayerFactory.keepsLoading]).
 */
@OptIn(UnstableApi::class)
class SessionLoadControl(targetBufferBytes: Int) : DefaultLoadControl(
    androidx.media3.exoplayer.upstream.DefaultAllocator(true, C.DEFAULT_BUFFER_SEGMENT_SIZE),
    15_000, 40_000, 1_500, PlayerFactory.STARVED_US.toInt() / 1000, targetBufferBytes, false, 0, false,
) {
    override fun shouldContinueLoading(parameters: androidx.media3.exoplayer.LoadControl.Parameters): Boolean =
        PlayerFactory.keepsLoading(super.shouldContinueLoading(parameters), parameters.bufferedDurationUs)
}

/**
 * The default renderers with a [TeeAudioProcessor] in the audio sink's processor chain (DefaultRenderersFactory's own sink
 * otherwise): the decoded PCM goes to [tap] as it passes, unchanged. Bitstream (passthrough) audio skips the chain.
 */
@OptIn(UnstableApi::class)
class TappedRenderersFactory(context: Context, private val tap: MusicTap) : DefaultRenderersFactory(context) {
    override fun buildAudioSink(context: Context, enableFloatOutput: Boolean, enableAudioTrackPlaybackParams: Boolean): androidx.media3.exoplayer.audio.AudioSink {
        val sink = androidx.media3.exoplayer.audio.DefaultAudioSink.Builder(context)
            .setEnableFloatOutput(enableFloatOutput)
            .setEnableAudioTrackPlaybackParams(enableAudioTrackPlaybackParams)
            .setAudioProcessors(arrayOf(androidx.media3.exoplayer.audio.TeeAudioProcessor(tap)))
            .build()
        // The music's clock for the tap: the time of each buffer the sink takes, and the time being heard (the sink's
        // position, which the player's own lip sync goes by), so the visuals analyse what is heard now.
        return object : androidx.media3.exoplayer.audio.ForwardingAudioSink(sink) {
            override fun handleBuffer(buffer: java.nio.ByteBuffer, presentationTimeUs: Long, encodedAccessUnitCount: Int): Boolean {
                tap.presenting(presentationTimeUs)
                val handled = super.handleBuffer(buffer, presentationTimeUs, encodedAccessUnitCount)
                if (tap.active) tap.heard(sink.getCurrentPositionUs(false))
                return handled
            }
        }
    }
}
