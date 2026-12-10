package com.snacks.player.tv.playback

import android.content.Context
import android.net.Uri
import androidx.media3.common.MediaItem
import androidx.media3.common.MediaMetadata
import androidx.media3.common.Player
import androidx.media3.exoplayer.ExoPlayer
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.MediaApi
import com.snacks.player.tv.api.ServerAddress
import com.snacks.player.tv.data.Artwork
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

/** Music rules from the desktop player (renderer/js/music/engine.js, codecs.js). Pure: unit-tested. */
object MusicRules {
    const val PLAYED_CAP_SECONDS = 240.0

    /** A song's own album cover (the album it is on, as its album or its parent), or null: never the song's own card. */
    fun albumCover(track: com.snacks.player.tv.api.Item): String? =
        track.album?.artwork?.let { it.poster ?: it.thumb } ?: track.parent?.artwork?.let { it.poster ?: it.thumb }

    private val CODEC = Regex("^[a-z0-9]{1,16}$")

    /** Seconds of listening that make a play count: half the track, capped at 240 s. */
    fun playedThreshold(durationSeconds: Double?): Double =
        if (durationSeconds != null && durationSeconds.isFinite() && durationSeconds > 0) minOf(PLAYED_CAP_SECONDS, durationSeconds * 0.5) else PLAYED_CAP_SECONDS

    /**
     * `GET /items/{id}/stream?codecs=…`: the codecs this TV decodes, so the server sends the original when it can and a FLAC
     * or AAC conversion otherwise. Only `[a-z0-9]` names, at most 16 (the server's rule).
     */
    fun streamPath(trackId: Int, codecs: Collection<String>): String {
        val list = codecs.filter { CODEC.matches(it) }.distinct().take(16)
        return "/api/media/v1/items/$trackId/stream" + if (list.isEmpty()) "" else "?codecs=" + list.joinToString(",")
    }

    /** Repeat cycles off → all → one → off, as the desktop's repeat button. */
    fun nextRepeat(mode: Int): Int = when (mode) {
        Player.REPEAT_MODE_OFF -> Player.REPEAT_MODE_ALL
        Player.REPEAT_MODE_ALL -> Player.REPEAT_MODE_ONE
        else -> Player.REPEAT_MODE_OFF
    }

    /** The playable tracks of an album and where [startId] sits among them (0 when absent). */
    fun queue(tracks: List<Item>, startId: Int?): Pair<List<Item>, Int> {
        val playable = tracks.filter { it.available }
        return playable to playable.indexOfFirst { it.id == startId }.coerceAtLeast(0)
    }
}

/**
 * Album playback for the whole app (it keeps playing while the viewer browses): a queue in one ExoPlayer, play/pause,
 * next and previous (the remote's media keys), and the listening count the server keeps (`/played` once half a track,
 * at most 240 s, was heard). Main thread only.
 */
class MusicController(
    private val context: Context,
    private val media: MediaApi,
    private val serverBase: () -> String?,
    private val token: () -> String?,
    private val scope: CoroutineScope,
    /** The TV's virtual surround switched off while music plays (SurroundBypass). */
    private val surround: SurroundBypass = SurroundBypass.forDevice(context),
) {
    init {
        surround.recover()
    }

    /** The music's decoded sound for Now Playing's visuals (inert until a visual shows: MusicTap.active). */
    val tap = MusicTap()

    data class State(
        val queue: List<Item> = emptyList(),
        val index: Int = -1,
        val playing: Boolean = false,
        val positionMs: Long = 0,
        val durationMs: Long = 0,
        val album: Item? = null,
        /** Where it plays from ("Playing from"): the album, or the artist whose songs these are (the desktop's context). */
        val from: Item? = null,
        val error: String? = null,
        val shuffle: Boolean = false,
        /** Player.REPEAT_MODE_OFF / _ALL / _ONE. */
        val repeat: Int = Player.REPEAT_MODE_OFF,
    ) {
        val current: Item? get() = queue.getOrNull(index)
        val active: Boolean get() = queue.isNotEmpty()
    }

    private val _state = MutableStateFlow(State())
    val state: StateFlow<State> = _state.asStateFlow()

    private var player: ExoPlayer? = null
    private var session: androidx.media3.session.MediaSession? = null
    private var ticker: Job? = null
    private var listenedMs = 0L
    private var reported = false

    private val listener = object : Player.Listener {
        override fun onMediaItemTransition(mediaItem: MediaItem?, reason: Int) {
            listenedMs = 0
            reported = false
            refresh()
        }

        override fun onIsPlayingChanged(isPlaying: Boolean) = refresh()

        // Music asked to play (not paused, not held by another app's sound, not ended): the TV's virtual surround off;
        // put back once the music has stopped sounding.
        override fun onEvents(player: Player, events: Player.Events) {
            surround.follow(
                player.playWhenReady &&
                    player.playbackSuppressionReason == Player.PLAYBACK_SUPPRESSION_REASON_NONE &&
                    (player.playbackState == Player.STATE_READY || player.playbackState == Player.STATE_BUFFERING),
            )
        }

        override fun onPlaybackStateChanged(playbackState: Int) {
            if (playbackState == Player.STATE_ENDED) queueEnded()
        }

        override fun onPlayerError(error: androidx.media3.common.PlaybackException) {
            _state.update { it.copy(error = "This track couldn't be played.") }
            // Skip to the next track rather than stopping the album.
            player?.let { if (it.hasNextMediaItem()) { it.seekToNextMediaItem(); it.prepare(); it.play() } }
        }
    }

    /** Plays [tracks] of [album] from [startIndex]; played from [from] (the album itself, or an artist). */
    fun play(album: Item?, tracks: List<Item>, startIndex: Int, from: Item? = album) {
        val base = serverBase() ?: return
        if (tracks.isEmpty()) return
        val codecs = CapabilityProbe.capabilities(context).audioCodecs
        val exo = player ?: PlayerFactory.create(context, base, token, audioTap = tap).also {
            it.addListener(listener)
            // Music: audio focus (another app's sound pauses it), a network wake lock to keep streaming when the TV shows
            // something else, and a media session so the remote's play/pause, next and previous reach it in or out of
            // the app.
            it.setAudioAttributes(
                androidx.media3.common.AudioAttributes.Builder()
                    .setUsage(androidx.media3.common.C.USAGE_MEDIA)
                    .setContentType(androidx.media3.common.C.AUDIO_CONTENT_TYPE_MUSIC)
                    .build(),
                true,
            )
            it.setWakeMode(androidx.media3.common.C.WAKE_MODE_NETWORK)
            session = runCatching { androidx.media3.session.MediaSession.Builder(context, it).setId("snacks-music").build() }.getOrNull()
            player = it
        }
        val items = tracks.map { track ->
            MediaItem.Builder()
                .setMediaId(track.id.toString())
                .setUri(ServerAddress.resolve(base, MusicRules.streamPath(track.id, codecs)))
                .setMediaMetadata(
                    MediaMetadata.Builder()
                        .setTitle(track.title)
                        .setArtist(track.artistName ?: album?.artistName ?: album?.artist?.title)
                        .setAlbumTitle(album?.title ?: track.album?.title ?: track.parent?.title)
                        .setArtworkUri(Artwork.url(base, album?.artwork?.poster ?: MusicRules.albumCover(track) ?: track.artwork.thumb, 500)?.let(Uri::parse))
                        .build(),
                )
                .build()
        }
        exo.setMediaItems(items, startIndex.coerceIn(0, items.size - 1), 0L)
        exo.prepare()
        exo.play()
        _state.value = State(queue = tracks, index = startIndex, playing = true, album = album, from = from)
        startTicker()
    }

    /**
     * The queue played to its end (repeat off): back to its first track, paused, so Play starts it again and Next and
     * Previous move from there (an ended player ignored all three).
     */
    /** Whether playback is asked for (playing, or about to; tests). */
    internal val playRequested: Boolean get() = player?.playWhenReady == true

    internal fun queueEnded() {
        val exo = player ?: return
        val first = exo.currentTimeline.takeIf { !it.isEmpty }?.getFirstWindowIndex(exo.shuffleModeEnabled) ?: 0
        exo.playWhenReady = false
        exo.seekTo(first, 0L)
        refresh()
    }

    fun toggle() {
        val exo = player ?: return
        if (exo.isPlaying) exo.pause() else exo.play()
        refresh()
    }

    /** Shuffle on / off (the desktop's Now Playing control). */
    fun toggleShuffle() {
        val exo = player ?: return
        exo.shuffleModeEnabled = !exo.shuffleModeEnabled
        _state.update { it.copy(shuffle = exo.shuffleModeEnabled) }
    }

    /** Repeat: off, the whole queue, this track (MusicRules.nextRepeat). */
    fun cycleRepeat() {
        val exo = player ?: return
        exo.repeatMode = MusicRules.nextRepeat(exo.repeatMode)
        _state.update { it.copy(repeat = exo.repeatMode) }
    }

    /** Pauses. */
    fun pause() {
        player?.pause()
        refresh()
    }

    /** Next track (Media keys: Next / Fast-forward). */
    fun next() {
        player?.takeIf { it.hasNextMediaItem() }?.seekToNextMediaItem()
        refresh()
    }

    /** Previous: back to the track's start after 3 s (ExoPlayer's rule, the desktop's RESTART_THRESHOLD_SECONDS), else the previous track. */
    fun previous() {
        player?.seekToPrevious()
        refresh()
    }

    /** A queue row chosen: that track from its start, playing (paused too), as the desktop's queue jump (autoplay). */
    fun skipTo(index: Int) {
        player?.let { queue ->
            queue.seekTo(index, 0L)
            queue.play()
        }
        refresh()
    }

    /** Stops and forgets the queue (a video starting, a sign-out). */
    fun stop() {
        surround.follow(false)
        ticker?.cancel()
        ticker = null
        session?.release()
        session = null
        player?.removeListener(listener)
        player?.release()
        player = null
        _state.value = State()
    }

    private fun startTicker() {
        if (ticker?.isActive == true) return
        ticker = scope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            while (isActive) {
                delay(TICK_MS)
                val exo = player ?: break
                if (exo.isPlaying) listenedMs += TICK_MS
                val track = _state.value.current
                val duration = exo.duration.takeIf { it > 0 }?.div(1000.0) ?: track?.durationSeconds
                if (track != null && !reported && listenedMs / 1000.0 >= MusicRules.playedThreshold(duration)) {
                    reported = true
                    val seconds = (listenedMs / 1000).toInt()
                    scope.launch(com.snacks.player.tv.LaunchFailures.handler) { runCatching { media.trackPlayed(track.id, seconds) } }
                }
                refresh()
            }
        }
    }

    private fun refresh() {
        val exo = player ?: return
        _state.update {
            it.copy(
                index = exo.currentMediaItemIndex,
                playing = exo.isPlaying,
                positionMs = exo.currentPosition,
                durationMs = exo.duration.takeIf { d -> d > 0 } ?: 0,
            )
        }
    }

    private companion object {
        const val TICK_MS = 1_000L
    }
}
