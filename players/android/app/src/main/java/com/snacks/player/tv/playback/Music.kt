package com.snacks.player.tv.playback

import android.content.Context
import android.net.Uri
import androidx.media3.common.MediaItem
import androidx.media3.common.MediaMetadata
import androidx.media3.common.Player
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.ShuffleOrder
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.MediaApi
import com.snacks.player.tv.api.ServerAddress
import com.snacks.player.tv.data.Artwork
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancelChildren
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlin.random.Random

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

    /** Media3 addresses the unshuffled playlist by index. Keep the same neighbours in
     * play order when an insertion shifts those indices, even for duplicate songs. */
    fun insertOrder(order: List<Int>, current: Int, count: Int, next: Boolean): List<Int> {
        val at = if (next) current + 1 else order.size
        val position = if (next) order.indexOf(current) + 1 else order.size
        return buildList(order.size + count) {
            order.forEachIndexed { index, value ->
                if (index == position) addAll(at until at + count)
                add(if (value >= at) value + count else value)
            }
            if (position == order.size) addAll(at until at + count)
        }
    }
}

/**
 * Music playback for the whole app (it keeps playing while the viewer browses): a queue in one ExoPlayer, play/pause,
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

    /** A song can occur several times, each with its own place and album context. */
    data class Entry(val key: Long, val track: Item, val album: Item?, val from: Item?)

    data class State(
        val entries: List<Entry> = emptyList(),
        val order: List<Int> = entries.indices.toList(),
        val index: Int = -1,
        val playing: Boolean = false,
        val positionMs: Long = 0,
        val durationMs: Long = 0,
        val error: String? = null,
        val shuffle: Boolean = false,
        /** Player.REPEAT_MODE_OFF / _ALL / _ONE. */
        val repeat: Int = Player.REPEAT_MODE_OFF,
    ) {
        val current: Item? get() = entries.getOrNull(index)?.track
        val album: Item? get() = entries.getOrNull(index)?.album
        val from: Item? get() = entries.getOrNull(index)?.from
        val active: Boolean get() = entries.isNotEmpty()
    }

    private var sequence = 0L
    // Cancelling a pending album load also releases the queue for the next selection.
    private val queueRequests = CoroutineScope(scope.coroutineContext + SupervisorJob(scope.coroutineContext[Job]))
    private val additions = Mutex()
    private val _notices = MutableSharedFlow<String>(extraBufferCapacity = 4)
    val notices = _notices.asSharedFlow()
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
        if (tracks.isEmpty()) return
        queueRequests.coroutineContext.cancelChildren()
        start(tracks.map { Entry(++sequence, it, album, from) }, startIndex)
    }

    private fun start(entries: List<Entry>, startIndex: Int) {
        val base = serverBase() ?: return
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
        val index = startIndex.coerceIn(entries.indices)
        exo.shuffleModeEnabled = false
        exo.setMediaItems(mediaItems(base, entries), index, 0L)
        exo.prepare()
        exo.play()
        _state.value = State(entries = entries, index = index, playing = true, repeat = exo.repeatMode)
        startTicker()
    }

    private fun mediaItems(base: String, entries: List<Entry>): List<MediaItem> {
        val codecs = CapabilityProbe.capabilities(context).audioCodecs
        return entries.map { (key, track, album) ->
            MediaItem.Builder()
                .setMediaId("${track.id}:$key")
                .setUri(ServerAddress.resolve(base, MusicRules.streamPath(track.id, codecs)))
                .setMediaMetadata(
                    MediaMetadata.Builder()
                        .setTitle(track.title)
                        .setArtist(track.artistName ?: track.artist?.title ?: track.grandparent?.title ?: album?.artistName ?: album?.artist?.title)
                        .setAlbumTitle(album?.title ?: track.album?.title ?: track.parent?.title)
                        .setArtworkUri(Artwork.url(base, album?.artwork?.poster ?: MusicRules.albumCover(track) ?: track.artwork.thumb, 500)?.let(Uri::parse))
                        .build(),
                )
                .build()
        }
    }

    /** Queue actions can be issued from cards as well as already-loaded detail pages.
     * Resolve them in press order and discard stale results after a new Play or profile change. */
    fun queueItem(item: Item, next: Boolean, source: Item? = null) {
        queueRequests.launch(com.snacks.player.tv.LaunchFailures.handler) {
            additions.withLock {
                try {
                    val detail = when (item.type) {
                        "album" -> if (item.tracks.isEmpty()) media.item(item.id) else item
                        "artist" -> if (item.topTracks.isEmpty()) media.item(item.id) else item
                        else -> item
                    }
                    ensureActive()
                    val tracks = when (detail.type) {
                        "album" -> detail.tracks
                        "artist" -> detail.topTracks
                        "track" -> listOf(detail)
                        else -> emptyList()
                    }
                    val origin = source ?: detail.takeUnless { it.type == "track" }
                    val empty = !_state.value.active
                    val added = enqueue(origin?.takeIf { it.type == "album" }, tracks, next, origin)
                    val label = if (detail.type == "artist") "Top songs by ${detail.title}" else detail.title
                    _notices.tryEmit(when {
                        added == 0 -> "No playable songs"
                        empty -> "Now playing · $label"
                        next -> "Up next · $label"
                        else -> "Added to queue · $label"
                    })
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (_: Exception) {
                    if (isActive) _notices.tryEmit("Couldn't add to the queue")
                }
            }
        }
    }

    /** Edit the live Media3 playlist without seeking, preparing, or changing play/pause. */
    fun enqueue(album: Item?, tracks: List<Item>, next: Boolean, from: Item? = album): Int {
        val base = serverBase() ?: return 0
        val added = tracks.filter { it.available }.map { Entry(++sequence, it, album, from) }
        if (added.isEmpty()) return 0
        val exo = player
        val before = _state.value
        if (exo == null || !before.active) {
            start(added, 0)
            return added.size
        }
        val current = exo.currentMediaItemIndex
        val at = if (next) current + 1 else before.entries.size
        val entries = before.entries.toMutableList().apply { addAll(at, added) }
        val order = MusicRules.insertOrder(before.order, current, added.size, next)
        exo.addMediaItems(at, mediaItems(base, added))
        // Media3 otherwise distributes additions randomly under shuffle.
        if (exo.shuffleModeEnabled) exo.setShuffleOrder(ShuffleOrder.DefaultShuffleOrder(order.toIntArray(), Random.nextLong()))
        _state.update { it.copy(entries = entries, order = order, index = current) }
        return added.size
    }

    /** Whether playback is asked for (playing, or about to; tests). */
    internal val playRequested: Boolean get() = player?.playWhenReady == true

    /**
     * The queue played to its end (repeat off): back to its first track, paused, so Play starts it again and Next and
     * Previous move from there (an ended player ignored all three).
     */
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
        val enabled = !exo.shuffleModeEnabled
        val order = _state.value.entries.indices.toList()
        val split = exo.currentMediaItemIndex + 1
        val playOrder = if (enabled) order.take(split) + order.drop(split).shuffled() else order
        if (enabled) exo.setShuffleOrder(ShuffleOrder.DefaultShuffleOrder(playOrder.toIntArray(), Random.nextLong()))
        exo.shuffleModeEnabled = enabled
        _state.update { it.copy(shuffle = enabled, order = playOrder) }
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
        queueRequests.coroutineContext.cancelChildren()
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
