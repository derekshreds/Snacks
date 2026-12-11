package com.snacks.player.tv.ui.player

import android.app.Application
import android.util.Log
import androidx.annotation.OptIn
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.MimeTypes
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.TrackSelectionOverride
import androidx.media3.common.Tracks
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.HttpDataSource
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.analytics.AnalyticsListener
import androidx.media3.exoplayer.source.LoadEventInfo
import androidx.media3.exoplayer.source.MediaLoadData
import androidx.media3.exoplayer.upstream.DefaultBandwidthMeter
import com.snacks.player.tv.data.SettingsOptions
import com.snacks.player.tv.playback.RecreateBudget
import com.snacks.player.tv.playback.Recovery
import com.snacks.player.tv.playback.WaitCause
import com.snacks.player.tv.playback.WaitLine
import com.snacks.player.tv.playback.WaitStatus
import java.io.IOException
import com.snacks.player.tv.AppGraph
import com.snacks.player.tv.BuildConfig
import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.CreateSessionRequest
import com.snacks.player.tv.api.DeviceProfileWire
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.PlaybackSession
import com.snacks.player.tv.api.ServerAddress
import com.snacks.player.tv.api.SnacksJson
import com.snacks.player.tv.api.TrickplayManifest
import com.snacks.player.tv.api.await
import com.snacks.player.tv.data.Catalog
import com.snacks.player.tv.playback.CapabilityProbe
import com.snacks.player.tv.playback.CreateRetry
import com.snacks.player.tv.playback.DeviceProfileBuilder
import com.snacks.player.tv.playback.EndOfTitle
import com.snacks.player.tv.playback.MenuOption
import com.snacks.player.tv.playback.PlaybackFlags
import com.snacks.player.tv.playback.PlayerFactory
import com.snacks.player.tv.playback.ProgressRules
import com.snacks.player.tv.playback.SessionReporter
import com.snacks.player.tv.playback.TrackMenus
import com.snacks.player.tv.playback.DirectPlayFallback
import com.snacks.player.tv.playback.QualityAction
import com.snacks.player.tv.playback.QualityChoice
import com.snacks.player.tv.playback.QualityLadder
import com.snacks.player.tv.playback.QualityMenu
import com.snacks.player.tv.playback.QualityRow
import com.snacks.player.tv.playback.SessionChange
import com.snacks.player.tv.playback.StallModel
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import com.snacks.player.tv.ui.PlayRequest
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import java.util.Locale

/**
 * One playback: creates the server session with this TV's device profile, plays what the server serves (HLS or the
 * Direct Play file) in ExoPlayer, reports progress, offers Skip Intro / Up Next / Skip Credits from the session's markers,
 * and ends the session when the viewer leaves.
 */
@OptIn(UnstableApi::class)
class PlayerViewModel(
    private val app: Application,
    private val graph: AppGraph,
    private val request: PlayRequest,
    /** Whether its player screen is still on the stack: a screen closed asks the server for no playback session. */
    private val live: () -> Boolean = { true },
) : ViewModel() {

    data class State(
        val starting: Boolean = true,
        val buffering: Boolean = false,
        val playing: Boolean = false,
        /** Playing or about to (buffering): what the Play/Pause button shows. */
        val playWhenReady: Boolean = false,
        val positionMs: Long = 0,
        val durationMs: Long = 0,
        val bufferedMs: Long = 0,
        val method: String = "",
        val audio: List<MenuOption> = emptyList(),
        val subtitles: List<MenuOption> = emptyList(),
        /** The Quality menu's rows (always some once the session is known) and what is playing ("Auto · 1080p · Direct Play"). */
        val quality: List<QualityRow> = emptyList(),
        val qualityLabel: String = "Quality",
        /** A passing word about quality (a cap for the connection, a change that failed), shown with the controls. */
        val qualityNote: String? = null,
        val trickplay: TrickplayManifest? = null,
        /** Where Skip Intro jumps to while it is offered, else null. */
        val skipIntro: Double? = null,
        val overlay: EndOfTitle.Overlay = EndOfTitle.Overlay.None,
        val next: Item? = null,
        /** The title itself (its picture and logo for the start-up screen, its year and rating for the top bar). */
        val art: Item? = null,
        /** Whole seconds before the next episode starts by itself (null: no countdown). */
        val countdown: Int? = null,
        val notice: String? = null,
        val error: String? = null,
        val finished: Boolean = false,
        /** Set when the next episode should replace this playback. */
        val playNext: PlayRequest? = null,
        val muted: Boolean = false,
        val speed: Float = 1f,
        /**
         * The subtitle cues showing now: words (drawn by the screen with the shared subtitle style) and the file's own
         * pictures (PGS, drawn where the file places them in [videoAspect]'s picture).
         */
        val cues: List<com.snacks.player.tv.playback.ShownCue> = emptyList(),
        /** The video picture's width over its height (0: not known yet; the whole screen then). */
        val videoAspect: Float = 0f,
        /** Why the picture waits (shown under the spinner), and what the viewer may do about it after 10 s. */
        val wait: WaitLine? = null,
        val offerBack: Boolean = false,
        val offerTryNow: Boolean = false,
    )

    private val _state = MutableStateFlow(State(muted = PlaybackFlags.muted))
    val state: StateFlow<State> = _state.asStateFlow()

    val player: ExoPlayer = PlayerFactory.create(app, graph.auth.serverBase ?: "http://localhost/", graph.auth::currentAccessToken)

    private var session: PlaybackSession? = null
    private var reporter: SessionReporter? = null
    private var intendedStart = 0.0
    private var started = false
    private var subtitleId: String? = null
    /** The chosen WebVTT's url being shown (fetched, or being fetched), its fetch, its cues once parsed, and their clock. */
    private var subtitleUrl: String? = null
    private var subtitleFetch: kotlinx.coroutines.Job? = null
    private var cueIndex: com.snacks.player.tv.playback.CueIndex? = null
    private var cueClock: kotlinx.coroutines.Job? = null
    /** The chosen subtitle shown from the file itself (Direct Play): its id while the player draws its cues. */
    private var embeddedShown: String? = null
    /** The loaded media's tracks are known (the file's own subtitle tracks among them). */
    private var tracksKnown = false
    /** An image track inside the file, not matched to the player's, was sent to be burned in (once a title). */
    private var imageFallbackTried = false
    /**
     * The audio track to switch to once the player's tracks are known: a carried choice (several versions: matchOnSession),
     * else in Direct Play the session's own (load).
     */
    private var pendingAudio: com.snacks.player.tv.api.SessionAudioTrack? = null
    /** Auto or a held quality, what the session was asked for, and a slow-link cap (QualityMenu). */
    private var choice = QualityChoice()
    /** A rung to hold once the reloaded stream lists its tracks (after a PATCH to a class). */
    private var pendingLock: String? = null
    private var patching = false
    /** The slow-link cap is asked for once per title (stall-model.js). */
    private var capAsked = false
    private val stalls = StallModel()
    private var lastSeekAt = 0L
    /** Direct Play this TV failed to decode was dropped once (the session made again without it). */
    private var directPlayDropped = false
    private var dolbyVisionDropped = false
    /** The title's own picture height (the Original's, or the Direct Play picture's), once known. */
    private var sourceHeight: Int? = null
    private var endDismissed = false
    private var autoplayNext = true
    private var countdownMs: Long? = null
    private var cardShown = false
    private var stopped = false
    private var lastRequest: CreateSessionRequest? = null
    private var waitCause: WaitCause = WaitCause.Starting
    private var waitVisibleSince: Long? = null
    private var recovering = false
    private val budget = RecreateBudget()
    /** Try now during a reconnect: asks the server again at once instead of at the next probe. */
    private val nudges = Channel<Unit>(Channel.CONFLATED)

    private val listener = object : Player.Listener {
        override fun onPlaybackStateChanged(playbackState: Int) {
            val now = System.currentTimeMillis()
            if (playbackState == Player.STATE_READY && !started) {
                started = true
                reporter?.report()
            }
            // The picture's waits, for the slow-link rule: a start, a seek or a 503 excuses a wait.
            if (playbackState == Player.STATE_BUFFERING && started) {
                val busy = waitCause.let { it is WaitCause.Preparing } || now - lastSeekAt < SEEK_EXCUSE_MS
                stalls.waitStart(now, isExcused = busy || recovering || patching)
            }
            if (playbackState == Player.STATE_READY) stalls.waitEnd(now)
            if (playbackState == Player.STATE_ENDED) ended()
            refresh()
        }

        override fun onIsPlayingChanged(isPlaying: Boolean) {
            graph.auth.playbackActive = player.playWhenReady
            reporter?.report()
            refresh()
        }

        override fun onPositionDiscontinuity(oldPosition: Player.PositionInfo, newPosition: Player.PositionInfo, reason: Int) {
            if (reason == Player.DISCONTINUITY_REASON_SEEK) {
                lastSeekAt = System.currentTimeMillis()
                stalls.excuse()
                reporter?.report()
            }
        }

        override fun onVideoSizeChanged(videoSize: androidx.media3.common.VideoSize) {
            if (videoSize.width > 0 && videoSize.height > 0) {
                val aspect = videoSize.width * videoSize.pixelWidthHeightRatio / videoSize.height
                if (aspect != _state.value.videoAspect) _state.update { it.copy(videoAspect = aspect) }
            }
            qualityMenu()
        }

        override fun onTracksChanged(tracks: Tracks) {
            _state.update { it.copy(audio = audioOptions(tracks)) }
            pendingLock?.let { id ->
                if (lockTo(id)) pendingLock = null
            }
            qualityMenu()
            // The session's audio track the player must switch to (carried after the create, or chosen by the server for
            // Direct Play): the file's track at its place in Direct Play, else the player's track of its language nearest in
            // channels (AudioTrackMatch).
            pendingAudio?.let { wanted ->
                val all = tracks.groups.filter { it.type == C.TRACK_TYPE_AUDIO }.flatMap { group -> (0 until group.length).map { group to it } }
                if (all.isEmpty()) return@let
                pendingAudio = null
                // A choice made on these very tracks stands: the viewer's, kept through a reload of the same file.
                if (all.any { (group, _) -> player.trackSelectionParameters.overrides.containsKey(group.mediaTrackGroup) }) return@let
                val listed = listedAudio()
                val candidates = all.map { (group, index) -> candidateOf(group.getTrackFormat(index)) }
                val at = com.snacks.player.tv.playback.AudioTrackMatch.pick(listed, wanted.index, candidates, directPlay = session?.method == "directPlay") ?: return@let
                val (group, index) = all[at]
                if (group.isTrackSelected(index)) return@let
                player.trackSelectionParameters = player.trackSelectionParameters.buildUpon()
                    .setOverrideForType(TrackSelectionOverride(group.mediaTrackGroup, index))
                    .build()
            }
            // The file's own subtitle tracks are known now (Direct Play): the chosen one may come from the file.
            if (tracks.groups.isNotEmpty() && !tracksKnown) {
                tracksKnown = true
                applySubtitle()
            }
        }

        // The cues of a subtitle track the file itself carries (Direct Play), as the player reads them.
        override fun onCues(cueGroup: androidx.media3.common.text.CueGroup) {
            if (embeddedShown == null) return
            val shown = cueGroup.cues.mapNotNull { com.snacks.player.tv.playback.ShownCue.of(it) }
            if (shown != _state.value.cues) _state.update { it.copy(cues = shown) }
        }

        override fun onPlayerError(error: PlaybackException) = failed(error)
    }

    /** What the last failed load said: the waiting picture's reason (status-model.js). */
    private val loads = object : AnalyticsListener {
        override fun onLoadError(
            eventTime: AnalyticsListener.EventTime,
            loadEventInfo: LoadEventInfo,
            mediaLoadData: MediaLoadData,
            error: IOException,
            wasCanceled: Boolean,
        ) {
            val http = error as? HttpDataSource.InvalidResponseCodeException
            val readyIn = http?.headerFields?.entries?.firstOrNull { it.key.equals("X-Snacks-Ready-In", ignoreCase = true) }?.value?.firstOrNull()
            val body = http?.responseBody?.let { String(it, Charsets.UTF_8) }
            val status = http?.responseCode ?: if (error is HttpDataSource.HttpDataSourceException) null else return
            if (status == 503) stalls.excuse()
            WaitStatus.causeOf(status, body, readyIn, System.currentTimeMillis())?.let { cause ->
                // A preparing estimate keeps the time it was first given, so its countdown runs instead of restarting.
                val previous = waitCause
                waitCause = if (cause is WaitCause.Preparing && previous is WaitCause.Preparing) cause.copy(sinceMs = previous.sinceMs) else cause
            }
        }

        override fun onLoadCompleted(eventTime: AnalyticsListener.EventTime, loadEventInfo: LoadEventInfo, mediaLoadData: MediaLoadData) {
            if (!recovering && waitCause !is WaitCause.Starting) waitCause = WaitCause.Waiting
        }
    }

    init {
        PlayersAlive.count.incrementAndGet()
        player.addListener(listener)
        player.addAnalyticsListener(loads)
        // No text track ever plays (the file's own neither): the chosen subtitle is fetched and drawn by the app.
        player.trackSelectionParameters = player.trackSelectionParameters.buildUpon().setTrackTypeDisabled(C.TRACK_TYPE_TEXT, true).build()
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) { start() }
        // Beside the session (never delaying it): the title's picture, logo, year and rating.
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            runCatching { graph.media.item(request.itemId) }.getOrNull()?.let { item -> _state.update { it.copy(art = item) } }
        }
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            while (isActive) {
                delay(TICK_MS)
                tick()
            }
        }
        // Another device (or the administrator) ended this session: stop here and say so.
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            graph.serverEvents.collect { event ->
                if (event.name != "session.ended") return@collect
                val body = runCatching { SnacksJson.parseToJsonElement(event.data).jsonObject }.getOrNull() ?: return@collect
                if ((body["sessionId"] as? kotlinx.serialization.json.JsonPrimitive)?.content == session?.sessionId) {
                    reporter?.stopReporting()
                    player.playWhenReady = false
                    _state.update { it.copy(error = "Playback was stopped on the server or from another device.") }
                }
            }
        }
    }

    private suspend fun start() {
        try {
            val profile = withContext(Dispatchers.Default) {
                DeviceProfileBuilder.build(CapabilityProbe.capabilities(app), CapabilityProbe.passthroughAudio(app))
            }
            // Debug builds log the device profile (codecs and limits only: nothing secret) to check what the TV reports.
            if (BuildConfig.DEBUG) Log.i("SnacksProfile", SnacksJson.encodeToString(DeviceProfileWire.serializer(), profile))
            val preferences = runCatching { graph.media.preferences() }.getOrNull()
            autoplayNext = preferences?.autoplayNext ?: true
            // The language the viewer reads subtitles in (a carried "off" keeps forced subtitles only in it).
            val readLanguage = preferences?.subtitleLanguage ?: preferences?.audioLanguage
            // Whether a forced track may be carried on its own (Settings › Auto-select forced subtitles).
            val autoForced = preferences?.autoForcedSubtitles != false
            val plain = CreateSessionRequest(itemId = request.itemId, startPositionSeconds = request.startSeconds, quality = SettingsOptions.sessionQuality(graph.settings.value), profile = profile)
            // The viewer's track choice carried from the title before (track-carry.js): with one version, its ids go into
            // the create (the server picks the method once); with several, the player switches after it (matchOnSession).
            val carried = request.carry?.takeIf { it.audio != null || it.subtitle != null || it.off }
            val versions = if (carried == null) emptyList() else runCatching { graph.media.item(request.itemId).versions }.getOrDefault(emptyList())
            val ids = if (carried != null && versions.size == 1) {
                val version = versions.first()
                com.snacks.player.tv.playback.TrackCarry.carryTracks(
                    carried,
                    version.audio.map { com.snacks.player.tv.playback.TrackCarry.AudioTrack(it.index, it.language, it.channels, it.codec, it.default) },
                    version.subtitles.map { com.snacks.player.tv.playback.TrackCarry.SubtitleTrack(it.id, it.language, title = it.title, forced = it.forced, imageBased = it.imageBased, default = it.default) },
                    request.playingLanguage,
                    readLanguage,
                    autoForced,
                )
            } else {
                null
            }
            // (Neither matched: the create as it would be without a choice carried.)
            val body = if (ids == null || (ids.audioIndex == null && ids.subtitleId == null)) plain else CreateSessionRequest(
                itemId = plain.itemId, versionId = versions.first().id, startPositionSeconds = plain.startPositionSeconds,
                audioIndex = ids.audioIndex, subtitleId = ids.subtitleId, quality = plain.quality, profile = plain.profile,
            )
            lastRequest = body
            choice = QualityChoice(requested = body.quality)
            val (created, fromFileDefault) = withoutBurnInWhereTheFilePlays(createWithRetry(body))
            // Several versions (or none known): the carried choice switched onto the session's own lists.
            val switches = if (carried != null && ids == null) {
                com.snacks.player.tv.playback.TrackCarry.matchOnSession(
                    carried,
                    created.audioTracks.map { com.snacks.player.tv.playback.TrackCarry.AudioTrack(it.index, it.language, it.channels, it.codec, selected = it.selected) },
                    created.subtitleTracks.map { com.snacks.player.tv.playback.TrackCarry.SubtitleTrack(it.id, it.language, label = it.label, forced = it.forced, imageBased = it.imageBased, selected = it.selected) },
                    request.playingLanguage,
                    readLanguage,
                    autoForced,
                )
            } else {
                null
            }
            // A carried choice switched onto this session's lists (several versions). Otherwise a Direct Play load plays the
            // session's own track (load).
            pendingAudio = switches?.audioIndex?.let { index -> created.audioTracks.firstOrNull { it.index == index } }
            if (stopped) {
                graph.appScope.launch { runCatching { graph.media.endSession(created.sessionId, null) } }
                return
            }
            session = created
            intendedStart = ProgressRules.startPositionFor(created.startPositionSeconds, request.startSeconds)
            subtitleId = fromFileDefault ?: chosenOf(created)
            // (A new session made later asks for no subtitle: the track inside the file is the player's, kept by id.)
            if (fromFileDefault != null) lastRequest = requestLike(body, subtitleId = "off")
            reporter = SessionReporter(graph.media, created, viewModelScope, graph.appScope, ::snapshot, ::sessionGone, graph.stateChanges::touch).also { it.start() }
            _state.update {
                it.copy(
                    method = created.method,
                    subtitles = subtitleMenu(created.subtitleTracks),
                    next = created.next,
                    notice = null,
                )
            }
            qualityMenu()
            load((intendedStart * 1000).toLong())
            player.playWhenReady = true
            // The carried subtitle switched onto this session (several versions): as the viewer's own choice.
            switches?.subtitleId?.let { id -> selectSubtitle(if (id == com.snacks.player.tv.playback.TrackCarry.OFF) null else id) }
            created.trickplayUrl?.let { url -> viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) { loadTrickplay(url) } }
        } catch (error: ApiException) {
            _state.update { it.copy(starting = false, notice = null, error = error.message) }
        } catch (cancel: CancellationException) {
            throw cancel
        } catch (error: Exception) {
            _state.update { it.copy(starting = false, notice = null, error = "This title couldn't start on this TV.") }
        }
    }

    /**
     * The create is not cancellable: once sent, the server holds a stream slot whether or not this screen is still here,
     * and only its answer names the session — a screen gone meanwhile releases it at once. A `503 capacity` (encoders busy,
     * the file still being read) is retried after the server's hint, a few times, with "Preparing…" on screen.
     */
    /**
     * The server's default subtitle ([created] asked for none: its rule picks, text above image in a tie), or one carried
     * from the title before (track-carry), may be an image track it burns in, which turns the whole title into a transcode. Where the file itself carries that track and can
     * play as it is, the TV plays it so instead and draws the track from the file, as one chosen by hand: the session is
     * asked for no subtitle (PATCH "off") before anything plays, and the server's own pick is kept. Returns the session to
     * play and that pick when it is to come from the file. When the file can't play as it is anyway, the server's burn-in
     * is asked for again. No server change: the create's own rule chooses the track, so it is exactly the server's.
     */
    private suspend fun withoutBurnInWhereTheFilePlays(created: PlaybackSession): Pair<PlaybackSession, String?> {
        val image = created.subtitleTracks.firstOrNull { it.selected && it.imageBased } ?: return created to null
        if (created.method == "directPlay" || com.snacks.player.tv.playback.EmbeddedSubtitles.streamIndex(image.id) == null) return created to null
        fun body(subtitle: String) = buildJsonObject {
            put("subtitleId", subtitle)
            put("positionSeconds", ProgressRules.round(created.startPositionSeconds))
        }
        val plain = try {
            graph.media.patchSession(created.sessionId, body("off"))
        } catch (error: ApiException) {
            return created to null
        }
        if (plain.method == "directPlay") return plain to image.id
        val burned = try {
            graph.media.patchSession(plain.sessionId, body(image.id))
        } catch (error: ApiException) {
            return plain to null
        }
        return burned to null
    }

    private suspend fun createWithRetry(body: CreateSessionRequest): PlaybackSession = CreateRetry.run(
        create = { createOnce(body) },
        onWaiting = { _state.update { it.copy(notice = "The server is preparing this title…") } },
    )

    /**
     * One create, every way a session is made (the start, Direct Play dropped, a recovery): never asked for once the
     * screen has closed, and once sent, a screen gone meanwhile ends the session it made as soon as it is named.
     */
    private suspend fun createOnce(body: CreateSessionRequest): PlaybackSession {
        if (!live()) throw CancellationException("the player closed")
        val pending = graph.appScope.async { graph.media.createSession(body) }
        try {
            return pending.await()
        } catch (cancel: CancellationException) {
            graph.appScope.launch { runCatching { graph.media.endSession(pending.await().sessionId, null) } }
            throw cancel
        }
    }

    /** A session made after this player stopped (a recovery or Direct Play dropped meanwhile): ended at once. */
    private fun endLate(made: PlaybackSession) {
        graph.appScope.launch { runCatching { graph.media.endSession(made.sessionId, null) } }
    }

    private suspend fun loadTrickplay(url: String) {
        repeat(3) {
            try {
                val manifest = graph.media.trickplay(url)
                _state.update { it.copy(trickplay = manifest) }
                return
            } catch (error: ApiException) {
                if (error.status != 503) return
                delay((error.retryAfterSeconds ?: 5).coerceIn(1, 30) * 1000L)
            }
        }
    }

    private fun mediaItem(current: PlaybackSession): MediaItem {
        val base = graph.auth.serverBase ?: ""
        val builder = MediaItem.Builder()
            .setUri(ServerAddress.resolve(base, current.playbackUrl))
            .setMediaId(current.sessionId)
        if (current.playbackUrl.endsWith(".m3u8") || current.mimeType.contains("mpegurl", ignoreCase = true)) {
            builder.setMimeType(MimeTypes.APPLICATION_M3U8)
        }
        return builder.build()
    }

    /**
     * (Re)loads the session's media at [positionMs]: the start, a new session (a recovery, a PATCH that changed the stream),
     * and an image subtitle burned in or left. A subtitle change is never one (applySubtitle).
     */
    private fun load(positionMs: Long) {
        val current = session ?: return
        // The re-buffer a (re)load brings is the load's, not the link's (the slow-link rule ignores it).
        lastSeekAt = System.currentTimeMillis()
        stalls.excuse()
        player.setMediaItem(mediaItem(current), positionMs.coerceAtLeast(0))
        // Direct Play reads the file itself, whose default audio track may not be the session's: the session's track (one
        // the create named, else the profile's preferred language, else the file's default, as the server chose) is
        // switched to once the file's tracks are known.
        if (current.method == "directPlay") pendingAudio = pendingAudio ?: current.audioTracks.firstOrNull { it.selected }
        // The new media's text tracks start off; the chosen one is switched on once its tracks are known (Direct Play).
        tracksKnown = false
        embeddedShown = null
        // (What the stream before showed goes with it: a picture from the file stayed up through a switch.)
        if (_state.value.cues.isNotEmpty()) _state.update { it.copy(cues = emptyList()) }
        player.trackSelectionParameters = player.trackSelectionParameters.buildUpon()
            .clearOverridesOfType(C.TRACK_TYPE_TEXT)
            .setTrackTypeDisabled(C.TRACK_TYPE_TEXT, true)
            .build()
        player.prepare()
        applySubtitle()
    }

    /**
     * The subtitle chosen when [created] starts: the server's selected track that this TV can show without a reload. On
     * Direct Play any track the file carries (text or image: the player reads it), else a text track with its WebVTT.
     */
    private fun chosenOf(created: PlaybackSession): String? = created.subtitleTracks.firstOrNull { track ->
        track.selected && (fromFile(created, track.id) || !track.imageBased && track.url != null)
    }?.id

    /** Whether [id] is a track inside the file [current] plays as it is (Direct Play): one the player itself can read. */
    private fun fromFile(current: PlaybackSession?, id: String?): Boolean =
        current?.method == "directPlay" && id != null && com.snacks.player.tv.playback.EmbeddedSubtitles.streamIndex(id) != null

    /** [id] as still chosen on [after] (a new session): kept when that session can show it, else Off. */
    private fun keptOn(after: PlaybackSession, id: String?): String? =
        after.subtitleTracks.firstOrNull { it.id == id && (it.url != null || fromFile(after, it.id)) }?.id

    /** The player's text track for the chosen subtitle [id], when the file carries it and it is matched for certain. */
    private fun embeddedGroupFor(id: String?): Tracks.Group? {
        val current = session
        if (!fromFile(current, id) || current == null || id == null) return null
        val groups = player.currentTracks.groups.filter { it.type == C.TRACK_TYPE_TEXT && it.length > 0 }
        val index = com.snacks.player.tv.playback.EmbeddedSubtitles.match(current.subtitleTracks, groups.map { it.getTrackFormat(0) })[id] ?: return null
        return groups[index]
    }

    /**
     * Shows the chosen subtitle from where it comes, with no reload: on Direct Play a track inside the file, from the file
     * (the player reads and decodes it: text, and PGS as pictures), once the file's tracks are known; otherwise the
     * server's WebVTT, fetched and drawn by the app (showSubtitleFile); Off: nothing. A track inside the file that can't
     * be matched for certain to the player's falls back to the WebVTT (an image track is burned in instead: selectSubtitle).
     */
    private fun applySubtitle() {
        val id = subtitleId
        if (fromFile(session, id) && !tracksKnown) {
            // Wait for the file's tracks: nothing is asked of the server for a track the file may carry.
            showSubtitleFile(null)
            return
        }
        val group = embeddedGroupFor(id)
        if (group != null) {
            showSubtitleFile(null)
            if (embeddedShown != id || !group.isSelected) {
                embeddedShown = id
                if (_state.value.cues.isNotEmpty()) _state.update { it.copy(cues = emptyList()) }
                player.trackSelectionParameters = player.trackSelectionParameters.buildUpon()
                    .setTrackTypeDisabled(C.TRACK_TYPE_TEXT, false)
                    .setOverrideForType(TrackSelectionOverride(group.mediaTrackGroup, 0))
                    .build()
            }
            return
        }
        val chosen = session?.subtitleTracks?.firstOrNull { it.id == id }
        if (chosen != null && chosen.imageBased && fromFile(session, id) && !imageFallbackTried) {
            // An image track inside the file the player's tracks can't be matched to for certain: burned in instead.
            imageFallbackTried = true
            burnIn(chosen)
            return
        }
        if (embeddedShown != null) {
            embeddedShown = null
            player.trackSelectionParameters = player.trackSelectionParameters.buildUpon()
                .clearOverridesOfType(C.TRACK_TYPE_TEXT)
                .setTrackTypeDisabled(C.TRACK_TYPE_TEXT, true)
                .build()
            if (_state.value.cues.isNotEmpty()) _state.update { it.copy(cues = emptyList()) }
        }
        showSubtitleFile(session?.subtitleTracks?.firstOrNull { it.id == id && !it.imageBased }?.url)
    }

    private fun snapshot(): SessionReporter.Snapshot = SessionReporter.Snapshot(
        positionSeconds = ProgressRules.reportedPosition(started, player.currentPosition / 1000.0, intendedStart),
        state = ProgressRules.stateOf(player.playWhenReady, player.playbackState == Player.STATE_BUFFERING),
        started = started,
    )

    /** Every half second: the clock, and the end-of-title overlay with its countdown (which only runs while playing). */
    private fun tick() {
        refresh()
        checkSlowLink(System.currentTimeMillis())
        if (!recovering && player.isPlaying) budget.healthy(System.currentTimeMillis())
        val current = _state.value
        if (current.overlay == EndOfTitle.Overlay.UpNext && cardShown && autoplayNext && player.isPlaying && current.playNext == null) {
            val left = (countdownMs ?: EndOfTitle.COUNTDOWN_SECONDS * 1000L) - TICK_MS
            countdownMs = left
            if (left <= 0) playNext() else _state.update { it.copy(countdown = ((left + 999) / 1000).toInt()) }
        } else if (current.overlay != EndOfTitle.Overlay.UpNext) {
            countdownMs = null
            if (current.countdown != null) _state.update { it.copy(countdown = null) }
        }
    }

    /** The waiting line while the picture waits (starting, buffering, recovering), with its offers after 10 s on screen. */
    private fun waitState(now: Long): Triple<WaitLine?, Boolean, Boolean> {
        val waiting = recovering || !started || player.playbackState == Player.STATE_BUFFERING
        if (!waiting || _state.value.error != null) {
            waitVisibleSince = null
            if (started && !recovering) waitCause = WaitCause.Waiting
            return Triple(null, false, false)
        }
        val since = waitVisibleSince ?: now.also { waitVisibleSince = it }
        val cause = when {
            recovering -> WaitCause.Restarting
            !started && waitCause == WaitCause.Waiting -> WaitCause.Starting
            waitCause == WaitCause.Waiting && slowLink() -> WaitCause.Slow
            else -> waitCause
        }
        val (back, tryNow) = WaitStatus.offers(cause, now - since)
        return Triple(WaitStatus.line(cause, now), back, tryNow)
    }

    /** The link carries less than the variant playing needs (the player's own bandwidth estimate). */
    private fun slowLink(): Boolean {
        val needed = neededBitrate() ?: return false
        val estimate = DefaultBandwidthMeter.getSingletonInstance(app).bitrateEstimate
        return estimate in 1 until needed
    }

    /**
     * What the picture playing needs (bit/s): its format's bitrate, else the session's first variant's (a progressive
     * Direct Play file usually has no bitrate in its format; the server sends the file's).
     */
    private fun neededBitrate(): Long? =
        player.videoFormat?.bitrate?.takeIf { it > 0 }?.toLong() ?: session?.variants?.firstOrNull()?.bitrate?.takeIf { it > 0 }

    /**
     * Direct Play on a link that can't carry the file (stall-model.js): after real rebuffers, ask the server once per title
     * for a bitrate cap (0.8 × the measured throughput); it then streams a version that fits. The Quality menu's first row
     * lifts the cap again.
     */
    private fun checkSlowLink(now: Long) {
        val current = session ?: return
        if (current.method != "directPlay" || !choice.auto || capAsked || patching || recovering || !started) return
        if (!stalls.stalled(now)) return
        val needed = neededBitrate() ?: return
        val estimate = DefaultBandwidthMeter.getSingletonInstance(app).bitrateEstimate
        if (!StallModel.slowLink(estimate, needed)) return
        capAsked = true
        val cap = StallModel.cap(estimate)
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            if (patch(maxBitrate = cap)) {
                choice = choice.copy(cap = cap)
                qualityMenu()
                note("Playing a lighter version for your connection. Quality lifts the limit.")
            }
        }
    }

    /** The Quality menu's rows and the label of what is playing, from the session and the picture playing now. */
    private fun qualityMenu() {
        val current = session ?: return
        val format = player.videoFormat
        val width = format?.width?.takeIf { it > 0 } ?: 0
        val height = format?.height?.takeIf { it > 0 } ?: 0
        val aspect = if (width > 0 && height > 0) width.toDouble() / height else 16.0 / 9
        val direct = current.method == "directPlay"
        val playing = if (direct) {
            current.variants.firstOrNull(QualityLadder::isOriginal) ?: current.variants.firstOrNull()
        } else {
            current.variants.firstOrNull { it.id == QualityMenu.playingVariant(current.variants, height, format?.bitrate ?: 0) }
        }
        // The source's height, kept across PATCHes: a session capped at a lower class no longer lists the Original, and
        // Auto must then go back to the server rather than only unlock the player (quality.js sourceClassOf).
        current.variants.firstOrNull(QualityLadder::isOriginal)?.height?.takeIf { it > 0 }?.let { sourceHeight = maxOf(sourceHeight ?: 0, it) }
        if (direct && height > 0) sourceHeight = maxOf(sourceHeight ?: 0, height)
        val rows = QualityMenu.rows(current, choice, playing?.id, aspect, sourceHeight = sourceHeight)
        val label = QualityMenu.label(current.method, choice, playing, width, height, aspect)
        if (rows != _state.value.quality || label != _state.value.qualityLabel) _state.update { it.copy(quality = rows, qualityLabel = label) }
    }

    /** Try now: ask again at once (a failed player is prepared again; a waiting one reloads where it is). */
    fun tryNow() {
        waitVisibleSince = System.currentTimeMillis()
        when {
            recovering -> nudges.trySend(Unit)
            player.playerError != null -> player.prepare()
            else -> player.seekTo(player.currentPosition)
        }
    }

    private fun refresh() {
        if (stopped) return
        val (wait, offerBack, offerTryNow) = waitState(System.currentTimeMillis())
        _state.update { it.copy(wait = wait, offerBack = offerBack, offerTryNow = offerTryNow) }
        val current = session
        val positionMs = if (started) player.currentPosition else (intendedStart * 1000).toLong()
        val durationMs = player.duration.takeIf { d -> d != C.TIME_UNSET && d > 0 } ?: ((current?.durationSeconds ?: 0.0) * 1000).toLong()
        val t = positionMs / 1000.0
        val markers = current?.markers
        _state.update {
            it.copy(
                starting = !started && it.error == null,
                buffering = player.playbackState == Player.STATE_BUFFERING,
                playing = player.isPlaying,
                playWhenReady = player.playWhenReady,
                positionMs = positionMs,
                durationMs = durationMs,
                bufferedMs = player.bufferedPosition,
                skipIntro = if (started && markers != null) EndOfTitle.skipIntroTarget(markers, t) else null,
                overlay = if (started && markers != null) {
                    EndOfTitle.overlay(t, current.durationSeconds, markers, hasNext = current.next != null, dismissed = endDismissed)
                } else {
                    EndOfTitle.Overlay.None
                },
            )
        }
    }

    /* ---------------- Controls ---------------- */

    fun togglePlay() {
        if (player.playbackState == Player.STATE_ENDED) return
        player.playWhenReady = !player.playWhenReady
        refresh()
    }

    fun play() {
        player.playWhenReady = true
    }

    fun pause() {
        player.playWhenReady = false
    }

    fun seekBy(deltaMs: Long) = seekTo(player.currentPosition + deltaMs)

    /** Playback speed (the Speed menu). */
    fun setSpeed(speed: Float) {
        player.setPlaybackSpeed(speed)
        _state.update { it.copy(speed = speed) }
    }

    fun seekTo(positionMs: Long) {
        if (!started) return
        val duration = player.duration.takeIf { it != C.TIME_UNSET && it > 0 } ?: Long.MAX_VALUE
        player.seekTo(positionMs.coerceIn(0, maxOf(0, duration - 1000)))
        refresh()
    }

    fun skipIntro() {
        val target = _state.value.skipIntro ?: return
        seekTo((target * 1000).toLong())
    }

    /** The Up Next card is on screen (not behind the controls or a menu): only then does its countdown run. */
    /** The card left the screen (a stall or the controls took it): its countdown starts over when it comes back. */
    fun endCardShown(shown: Boolean) {
        if (cardShown && !shown) {
            countdownMs = null
            if (_state.value.countdown != null) _state.update { it.copy(countdown = null) }
        }
        cardShown = shown
    }

    /** Back on the end-of-title card: hide it and keep watching the credits. */
    fun dismissEnd() {
        endDismissed = true
        countdownMs = null
        refresh()
    }

    /** Up Next now (Select on the card, or the countdown ran out). */
    fun playNext() {
        val next = session?.next ?: return
        val show = next.grandparent?.title ?: request.title
        val code = Catalog.episodeCode(next.parentIndex, next.index)
        // The viewer's track choice goes with it (track-carry.js), and the language this one played in.
        val playing = (playingAudio() ?: session?.audioTracks?.firstOrNull())?.language
        _state.update { it.copy(playNext = PlayRequest(next.id, show, listOfNotNull(code, next.title).joinToString(" · "), startSeconds = 0.0, carry = carry, playingLanguage = playing)) }
        stop()
    }

    /**
     * The viewer's audio and subtitle choice, carried to the next title (track-carry.js): a choice made in the player's
     * menus, or carried in from the title before. Null parts: the next title's own (the profile's preferences).
     */
    private var carry: com.snacks.player.tv.playback.TrackCarry.Choice? = request.carry

    /**
     * The session's audio track the player plays now, or is switching to (a track chosen but not yet switched: its override,
     * or one still waiting for the tracks), else the session's own selected track. The player's track is matched as
     * AudioTrackMatch.listedFor does (its place in Direct Play), a tie between renditions that look the same going to the
     * session's own.
     */
    private fun playingAudio(): com.snacks.player.tv.api.SessionAudioTrack? {
        pendingAudio?.let { return it }
        val current = session ?: return null
        val selected = current.audioTracks.firstOrNull { it.selected }
        val all = player.currentTracks.groups.filter { it.type == C.TRACK_TYPE_AUDIO }.flatMap { g -> (0 until g.length).map { g to it } }
        val overrides = player.trackSelectionParameters.overrides
        val position = all.indexOfFirst { (g, i) -> overrides[g.mediaTrackGroup]?.trackIndices?.contains(i) == true }
            .takeIf { it >= 0 } ?: all.indexOfFirst { (g, i) -> g.isTrackSelected(i) }
        val match = if (position < 0) null else com.snacks.player.tv.playback.AudioTrackMatch.listedFor(
            listedAudio(), all.map { (g, i) -> candidateOf(g.getTrackFormat(i)) }, position,
            directPlay = current.method == "directPlay", current = selected?.index,
        )
        return match?.let { m -> current.audioTracks.firstOrNull { it.index == m.index } } ?: selected
    }

    /** The session's audio tracks as AudioTrackMatch reads them (languages as the player writes them). */
    private fun listedAudio(): List<com.snacks.player.tv.playback.AudioTrackMatch.Listed> =
        session?.audioTracks.orEmpty().map { com.snacks.player.tv.playback.AudioTrackMatch.Listed(it.index, languageOf(it.language), it.channels, it.codec.ifBlank { null }) }

    /** A player audio track as AudioTrackMatch reads it. */
    private fun candidateOf(format: androidx.media3.common.Format): com.snacks.player.tv.playback.AudioTrackMatch.Candidate =
        com.snacks.player.tv.playback.AudioTrackMatch.Candidate(format.language, format.channelCount, com.snacks.player.tv.playback.AudioTrackMatch.codecOf(format.sampleMimeType))

    /** A server language code as the player writes it ("spa" → "es"). */
    @OptIn(UnstableApi::class)
    private fun languageOf(code: String?): String? = code?.takeIf { it.isNotBlank() && it != "und" }?.let(androidx.media3.common.util.Util::normalizeLanguageCode)

    /** Skip Credits with nothing next: the title is done. */
    fun skipCredits() = ended()

    fun selectAudio(id: String?) {
        val parts = id?.split(':') ?: return
        // The tracks may have changed since the menu was built (a recovery, another quality): nothing unless that very
        // audio track is still there.
        val group = parts.getOrNull(0)?.toIntOrNull()?.let { player.currentTracks.groups.getOrNull(it) } ?: return
        val track = parts.getOrNull(1)?.toIntOrNull() ?: return
        if (group.type != androidx.media3.common.C.TRACK_TYPE_AUDIO || track !in 0 until group.length) return
        player.trackSelectionParameters = player.trackSelectionParameters.buildUpon()
            .setOverrideForType(TrackSelectionOverride(group.mediaTrackGroup, track))
            .build()
        // The viewer's choice, carried to the next title: described as the server lists it (its language as the server
        // writes it, its channels and codec) — the server's track at the chosen one's place in Direct Play (AudioTrackMatch).
        val chosen = group.getTrackFormat(track)
        val all = player.currentTracks.groups.filter { it.type == C.TRACK_TYPE_AUDIO }.flatMap { g -> (0 until g.length).map { g to it } }
        val position = all.indexOfFirst { (g, i) -> g.mediaTrackGroup == group.mediaTrackGroup && i == track }
        val match = com.snacks.player.tv.playback.AudioTrackMatch.listedFor(
            listedAudio(), all.map { (g, i) -> candidateOf(g.getTrackFormat(i)) }, position, directPlay = session?.method == "directPlay",
        )
        val listed = match?.let { m -> session?.audioTracks.orEmpty().firstOrNull { it.index == m.index } }
        val audio = com.snacks.player.tv.playback.TrackCarry.describeAudio(listed?.language ?: chosen.language, listed?.channels ?: chosen.channelCount, listed?.codec ?: chosen.codecs)
        carry = (carry ?: com.snacks.player.tv.playback.TrackCarry.Choice(null, null)).copy(audio = audio)
    }

    /** The viewer's subtitle choice ([target]; null: Off), carried to the next title. */
    private fun carrySubtitle(target: com.snacks.player.tv.api.SessionSubtitleTrack?) {
        val described = target?.let {
            com.snacks.player.tv.playback.TrackCarry.describeSubtitle(
                com.snacks.player.tv.playback.TrackCarry.SubtitleTrack(it.id, it.language, label = it.label, forced = it.forced, imageBased = it.imageBased),
            )
        }
        carry = (carry ?: com.snacks.player.tv.playback.TrackCarry.Choice(null, null)).copy(subtitle = described, off = target == null)
    }

    /**
     * Shows a text subtitle from the server's WebVTT at [url] (null: none), as the desktop's #applySubtitle: fetched by the
     * app, parsed, and its cues drawn from the player's position, so the video never waits for it (a first conversion may
     * read the whole file) and a change never reloads the stream. Used for a repackaged stream (HLS) and a separate
     * subtitle file. Fetched again whenever the chosen track's url changes, as the desktop keys on the url: a new session,
     * a recovery, a PATCH that moved the timeline; an answer for a url no longer chosen is dropped. Nothing shows until its
     * cues arrive. A 503 (still converting) is asked again after its Retry-After, a cut connection after 2 s, 5 times at
     * most; a 404 says "These subtitles can't be shown.", anything else the subtitle notice, and subtitles go Off.
     */
    private fun showSubtitleFile(url: String?) {
        if (url == subtitleUrl) return
        subtitleFetch?.cancel()
        subtitleFetch = null
        subtitleUrl = url
        showCues(null)
        if (url == null) return
        subtitleFetch = viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            var attempt = 0
            while (true) {
                val answer = fetchSubtitle(url)
                if (subtitleUrl != url) return@launch
                if (answer is com.snacks.player.tv.playback.CueIndex) {
                    showCues(answer)
                    return@launch
                }
                val failure = answer as SubtitleFailure
                when (val after = com.snacks.player.tv.playback.SubtitleFetchAfter.decide(failure.status, failure.retryAfterSeconds, attempt)) {
                    is com.snacks.player.tv.playback.SubtitleFetchAfter.Retry -> {
                        attempt++
                        delay(after.delayMs)
                    }
                    com.snacks.player.tv.playback.SubtitleFetchAfter.CantShow -> return@launch subtitleFailed("These subtitles can't be shown.")
                    com.snacks.player.tv.playback.SubtitleFetchAfter.Failed -> return@launch subtitleFailed("These subtitles couldn't be loaded.")
                }
            }
        }
    }

    /** A failed fetch of the chosen WebVTT: its status (null: no answer) and the server's Retry-After. */
    private class SubtitleFailure(val status: Int?, val retryAfterSeconds: Long?)

    /** The WebVTT at [url] parsed, or why not. Waits as long as the server takes; leaving the player cancels it. */
    private suspend fun fetchSubtitle(url: String): Any {
        val request = okhttp3.Request.Builder().url(ServerAddress.resolve(graph.auth.serverBase ?: "", url)).header("Accept", "text/vtt").build()
        SubtitleFetches.running.incrementAndGet()
        return try {
            val answer = graph.subtitleClient.newCall(request).await()
            if (answer.code !in 200..299) return SubtitleFailure(answer.code, answer.retryAfter?.trim()?.toLongOrNull())
            withContext(Dispatchers.Default) { com.snacks.player.tv.playback.CueIndex.parse(answer.text.toByteArray(Charsets.UTF_8)) }
        } catch (cancel: CancellationException) {
            throw cancel
        } catch (error: IOException) {
            SubtitleFailure(null, null)
        } catch (error: RuntimeException) {
            // A file the parser rejects: a failed subtitle, never a stopped film.
            SubtitleFailure(0, null)
        } finally {
            SubtitleFetches.running.decrementAndGet()
        }
    }

    /** The parsed cues of the chosen WebVTT ([index]), drawn from the player's position; null: none (cleared). */
    private fun showCues(index: com.snacks.player.tv.playback.CueIndex?) {
        cueIndex = index
        cueClock?.cancel()
        cueClock = null
        if (index == null) {
            if (_state.value.cues.isNotEmpty()) _state.update { it.copy(cues = emptyList()) }
            return
        }
        // Every 50 ms (the desktop updates every frame): only a change of the cues showing reaches the screen.
        cueClock = viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            while (isActive) {
                val now = index.at(player.currentPosition).map { com.snacks.player.tv.playback.ShownCue.Words(it) }
                if (now != _state.value.cues) _state.update { it.copy(cues = now) }
                delay(CUE_TICK_MS)
            }
        }
    }

    /** The chosen subtitle couldn't be shown: subtitles Off and a word on screen ([words]). The video plays on. */
    private fun subtitleFailed(words: String) {
        subtitleId = null
        applySubtitle()
        _state.update { it.copy(subtitles = subtitleMenu(), notice = words) }
    }

    /**
     * The image subtitle the server burns into the stream now (the session's selected image track), if any. Never on
     * Direct Play: the file plays as it is there, and a track inside it is the player's own.
     */
    private fun burned(tracks: List<com.snacks.player.tv.api.SessionSubtitleTrack> = session?.subtitleTracks.orEmpty()): String? =
        if (session?.method == "directPlay") null else tracks.firstOrNull { it.selected && it.imageBased }?.id

    /**
     * The Subtitles menu: what is burned in, else the subtitle chosen, else Off. "Burned in" beside an image track only
     * where it really will be burned in, as on the desktop: not one inside a file played as it is (Direct Play).
     */
    private fun subtitleMenu(tracks: List<com.snacks.player.tv.api.SessionSubtitleTrack> = session?.subtitleTracks.orEmpty()) =
        TrackMenus.subtitleOptions(
            tracks,
            burned(tracks) ?: subtitleId,
            burnsIn = { it.imageBased && !fromFile(session, it.id) },
            fromFile = { fromFile(session, it.id) },
        ) { code ->
            Locale.forLanguageTag(code).displayLanguage.ifBlank { code }
        }

    /**
     * An image subtitle chosen, or the one burned in now left (as the desktop does, player.js #selectSubtitle): the server
     * burns it into the video, so the session is asked for it (`PATCH { subtitleId: id | "off" }` at the current
     * position) and the stream reloads on the answer, at that position. A refusal (422 subtitle_burnin_unavailable, or
     * any failure) leaves the session as it was: a notice says so, and the menu keeps showing what plays.
     */
    private fun burnIn(target: com.snacks.player.tv.api.SessionSubtitleTrack?) {
        val before = subtitleId
        // A text track chosen over a burned one: asked of the server too (it stops burning), then its WebVTT plays.
        subtitleId = target?.takeIf { !it.imageBased && it.url != null }?.id
        _state.update { it.copy(notice = null) }
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            val done = patch(subtitle = target?.id ?: "off") { error ->
                val words = error.message?.trim().orEmpty()
                _state.update { it.copy(notice = if (error.code == "subtitle_burnin_unavailable" && words.isNotEmpty()) words else "These subtitles can't be shown on this title right now.") }
            }
            if (!done) {
                subtitleId = before
                applySubtitle()
                _state.update { it.copy(subtitles = subtitleMenu()) }
            }
        }
    }

    fun selectSubtitle(id: String?) {
        val tracks = session?.subtitleTracks.orEmpty()
        val target = tracks.firstOrNull { it.id == id }
        val burnedNow = burned(tracks)
        if (id == null || target != null) carrySubtitle(target)
        // Text, Off, or a track inside the file played as it is (Direct Play: text or image, matched for certain): the
        // stream plays on (no reload, no server request for the file's own); only what is drawn over it changes.
        val fromTheFile = target != null && fromFile(session, target.id) && (!tracksKnown || embeddedGroupFor(target.id) != null)
        if (burnedNow == null && (target == null || !target.imageBased || fromTheFile)) {
            if (id == subtitleId) return
            subtitleId = id
            applySubtitle()
            _state.update { it.copy(subtitles = subtitleMenu(), notice = null) }
            return
        }
        if (id == burnedNow) return
        burnIn(target)
    }

    /**
     * A Quality row (QualityMenu): Auto lets the player adapt over the server's ladder (and step down by itself on Direct
     * Play); a listed rung locks the player to it (the server: "a numeric quality is a client-side level lock on an HLS
     * session"); a quality the session doesn't list is asked of the server (PATCH), and the stream reloads when it changed.
     */
    fun chooseQuality(action: QualityAction?) {
        when (action) {
            null -> return
            QualityAction.Auto -> {
                player.trackSelectionParameters = player.trackSelectionParameters.buildUpon().clearOverridesOfType(C.TRACK_TYPE_VIDEO).build()
                choice = choice.copy(auto = true, locked = null)
            }
            QualityAction.KeepOriginal -> choice = choice.copy(auto = false, locked = QualityLadder.ORIGINAL)
            is QualityAction.Lock -> if (lockTo(action.variantId)) choice = choice.copy(auto = false, locked = action.variantId)
            is QualityAction.Patch -> viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
                if (patch(quality = action.quality)) {
                    val auto = action.quality == "auto"
                    val target = if (auto) null else variantFor(action.quality)
                    choice = choice.copy(auto = auto, locked = target, requested = action.quality)
                    pendingLock = target?.takeIf { session?.method != "directPlay" }
                }
                qualityMenu()
            }
            QualityAction.Uncap -> viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
                if (patch(quality = choice.requested, uncap = true)) {
                    choice = choice.copy(cap = null)
                    _state.update { it.copy(qualityNote = null) }
                }
                qualityMenu()
            }
        }
        qualityMenu()
    }

    /** Holds the player on the listed rung [variantId]; false when the stream's tracks don't show it (yet). */
    private fun lockTo(variantId: String): Boolean {
        val variant = session?.variants?.firstOrNull { it.id == variantId } ?: return false
        val group = player.currentTracks.groups.firstOrNull { it.type == C.TRACK_TYPE_VIDEO } ?: return false
        val formats = (0 until group.length).map { group.getTrackFormat(it).height to group.getTrackFormat(it).bitrate }
        val index = TrackMenus.matchVariant(variant, formats) ?: return false
        player.trackSelectionParameters = player.trackSelectionParameters.buildUpon()
            .setOverrideForType(TrackSelectionOverride(group.mediaTrackGroup, index))
            .build()
        return true
    }

    /** The session's variant for a quality ("original" or a class): that class, else the best below it (variantForQuality). */
    private fun variantFor(quality: String): String? {
        val variants = session?.variants.orEmpty()
        if (quality == "original") return variants.firstOrNull(QualityLadder::isOriginal)?.id
        val target = quality.toIntOrNull() ?: return null
        return variants
            .mapNotNull { variant -> QualityLadder.variantClass(variant)?.let { variant to it } }
            .filter { it.second <= target }
            .sortedWith(compareByDescending<Pair<com.snacks.player.tv.api.SessionVariant, Int>> { it.second }.thenByDescending { QualityLadder.isOriginal(it.first) }.thenByDescending { it.first.bitrate })
            .firstOrNull()?.first?.id
    }

    /**
     * `PATCH /playback/sessions/{id}` with another quality or bitrate cap at the current position (session.js amend). The
     * answer may name a replacement session (a new reporter) and need a reload (session.js needsReload); the change is
     * carried into a session made again later (recovery). False when it failed (the session is unchanged).
     */
    private suspend fun patch(
        quality: String? = null,
        maxBitrate: Long? = null,
        uncap: Boolean = false,
        /** A subtitle the server is to burn in (an image track's id), or "off", or a text track's id (burning stops). */
        subtitle: String? = null,
        /** A refusal of this change (else "Couldn't change the quality right now."). */
        refused: ((ApiException) -> Unit)? = null,
    ): Boolean {
        val before = session ?: return false
        if (patching || recovering || stopped) return false
        patching = true
        val position = if (started) player.currentPosition / 1000.0 else intendedStart
        // The viewer's subtitle through a switch between Direct Play and a repackaged stream (subtitleThrough).
        val through = if (subtitle == null) subtitleThrough(before, quality, maxBitrate, uncap) else null
        val asked = subtitle ?: through?.ask
        // The audio track playing stays through the change: named, so the server's new stream carries it (a choice made in
        // the player's own menu is the player's alone until then).
        val playing = playingAudio()
        val body = buildJsonObject {
            if (playing != null) put("audioIndex", playing.index)
            if (quality != null) put("quality", quality)
            if (uncap) put("maxBitrate", JsonNull) else if (maxBitrate != null) put("maxBitrate", maxBitrate)
            if (asked != null) put("subtitleId", asked)
            put("positionSeconds", ProgressRules.round(position))
        }
        val after = try {
            graph.media.patchSession(before.sessionId, body)
        } catch (cancel: CancellationException) {
            patching = false
            throw cancel
        } catch (error: ApiException) {
            patching = false
            if (Recovery.afterEnd(error.status, error.code, error.reason) == Recovery.Action.Recreate) {
                sessionGone(error)
            } else if (through?.burns == true && error.code == "subtitle_burnin_unavailable") {
                // The picture track can't be burned in here: the change goes on without it, the subtitles Off (the file's
                // picture cleared at once), and the notice says why.
                val words = error.message?.trim().orEmpty()
                subtitleId = null
                applySubtitle()
                if (_state.value.cues.isNotEmpty()) _state.update { it.copy(cues = emptyList()) }
                val done = patch(quality, maxBitrate, uncap, subtitle = "off", refused)
                _state.update { it.copy(subtitles = subtitleMenu(), notice = words.ifEmpty { "These subtitles can't be shown on this title right now." }) }
                return done
            } else if (refused != null) {
                refused(error)
            } else {
                note("Couldn't change the quality right now.")
            }
            return false
        }
        patching = false
        if (stopped) return false
        val reload = SessionChange.needsReload(before, after)
        session = after
        if (after.sessionId != before.sessionId) {
            reporter?.stopReporting()
            reporter = SessionReporter(graph.media, after, viewModelScope, graph.appScope, ::snapshot, ::sessionGone, graph.stateChanges::touch).also { it.start() }
            // A new session has its own thumbnails.
            _state.update { it.copy(trickplay = null) }
            after.trickplayUrl?.let { url -> viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) { loadTrickplay(url) } }
        }
        lastRequest = lastRequest?.let { last ->
            requestLike(last, quality = quality ?: last.quality, maxBitrate = if (uncap) null else maxBitrate ?: last.maxBitrate, subtitleId = asked ?: last.subtitleId)
        }
        subtitleId = through?.chosenOn(after) ?: keptOn(after, subtitleId)
        // (A burn-in dropped to go back to Direct Play, and the stream still repackaged: asked burned in again.)
        val burnAgain = through?.dropped?.takeIf { after.method != "directPlay" }?.let { id -> after.subtitleTracks.firstOrNull { it.id == id } }
        _state.update { it.copy(method = after.method, subtitles = subtitleMenu(after.subtitleTracks)) }
        if (reload) {
            val resume = player.playWhenReady
            player.trackSelectionParameters = player.trackSelectionParameters.buildUpon().clearOverridesOfType(C.TRACK_TYPE_VIDEO).build()
            intendedStart = position
            load((position * 1000).toLong())
            player.playWhenReady = resume
        }
        reporter?.report()
        if (burnAgain != null) burnIn(burnAgain)
        return true
    }

    /**
     * The viewer's subtitle through a PATCH that may move the stream between Direct Play and a repackaged one ([ask]: what
     * the PATCH asks for it; [chosenOn]: what is chosen on the answer). Leaving Direct Play (a lower quality or a cap) with a
     * picture track of the file shown from the file: the same PATCH asks it burned in; on the answer it is the server's
     * (Burned in), or still the file's if the stream stayed Direct Play. Going back (Auto, Original, the cap lifted) with
     * a picture track burned in: the PATCH drops the burn-in (else the stream stays repackaged for it), and on a Direct
     * Play answer the file's own track is drawn again. Text goes through as it is: the file's track on Direct Play, the
     * same track's WebVTT on a repackaged stream (keptOn). Null: nothing to carry.
     */
    private fun subtitleThrough(before: PlaybackSession, quality: String?, maxBitrate: Long?, uncap: Boolean): SubtitleThrough? {
        val chosen = subtitleId
        val leaving = before.method == "directPlay" && ((quality != null && quality != "auto" && quality != "original") || maxBitrate != null)
        val coming = before.method != "directPlay" && (quality == "auto" || quality == "original" || uncap)
        val picture = before.subtitleTracks.firstOrNull { it.id == chosen && it.imageBased }
        if (leaving && picture != null && fromFile(before, picture.id)) return SubtitleThrough(ask = picture.id, burns = true) { after ->
            if (after.method == "directPlay") picture.id else null
        }
        val burnedNow = burned(before.subtitleTracks)
        if (coming && burnedNow != null) return SubtitleThrough(ask = "off", burns = false, dropped = burnedNow) { after ->
            burnedNow.takeIf { fromFile(after, it) }
        }
        return null
    }

    private class SubtitleThrough(val ask: String, val burns: Boolean, val dropped: String? = null, val chosenOn: (PlaybackSession) -> String?)

    /** A copy of a create request with another quality, cap, profile or start. */
    private fun requestLike(
        base: CreateSessionRequest,
        quality: String = base.quality,
        maxBitrate: Long? = base.maxBitrate,
        profile: DeviceProfileWire = base.profile,
        startSeconds: Double? = base.startPositionSeconds,
        subtitleId: String? = base.subtitleId,
    ) = CreateSessionRequest(
        itemId = base.itemId, versionId = base.versionId, startPositionSeconds = startSeconds, audioIndex = base.audioIndex,
        subtitleId = subtitleId, quality = quality, maxBitrate = maxBitrate, profile = profile,
    )

    /**
     * Direct Play this TV turned out not to decode (device-profile.js): a new session of the same title at the same point
     * with Direct Play off, so the server streams a version it can play. Once per title. [withoutDolbyVision]: the Dolby
     * Vision decoder was what failed, so the profile names no Dolby Vision profile either (the base layer comes instead).
     */
    private fun dropDirectPlay(withoutDolbyVision: Boolean = false) {
        val request = lastRequest ?: return
        directPlayDropped = true
        if (withoutDolbyVision) dolbyVisionDropped = true
        recovering = true
        val position = snapshot().positionSeconds
        val resume = player.playWhenReady
        reporter?.end(snapshot())
        reporter = null
        refresh()
        val body = requestLike(
            request,
            profile = request.profile.copy(
                directPlay = com.snacks.player.tv.api.DirectPlayWire(emptyList(), emptyList(), emptyList()),
                dolbyVision = if (dolbyVisionDropped) emptyList() else request.profile.dolbyVision,
            ),
            startSeconds = ProgressRules.round(position),
            // (A picture track shown from the file: burned in by the new, repackaged stream.)
            subtitleId = session?.subtitleTracks?.firstOrNull { it.id == subtitleId && it.imageBased && fromFile(session, it.id) }?.id ?: request.subtitleId,
        )
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            val again = try {
                createWithRetry(body)
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (error: Exception) {
                null
            }
            recovering = false
            if (again == null || stopped) {
                if (again == null) _state.update { it.copy(error = "This title couldn't play on this TV.") } else endLate(again)
                return@launch
            }
            session = again
            lastRequest = body
            intendedStart = position
            subtitleId = keptOn(again, subtitleId)
            _state.update { it.copy(method = again.method, subtitles = subtitleMenu(again.subtitleTracks), error = null) }
            reporter = SessionReporter(graph.media, again, viewModelScope, graph.appScope, ::snapshot, ::sessionGone, graph.stateChanges::touch).also { it.start() }
            _state.update { it.copy(trickplay = null) }
            again.trickplayUrl?.let { url -> viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) { loadTrickplay(url) } }
            qualityMenu()
            load((position * 1000).toLong())
            player.playWhenReady = resume
            refresh()
        }
    }

    /** A passing word about quality: shown with the controls, gone after a few seconds (never a waiting picture's title). */
    private fun note(text: String) {
        _state.update { it.copy(qualityNote = text) }
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            delay(NOTE_MS)
            _state.update { if (it.qualityNote == text) it.copy(qualityNote = null) else it }
        }
    }

    private fun audioOptions(tracks: Tracks): List<MenuOption> = buildList {
        tracks.groups.forEachIndexed { g, group ->
            if (group.type != C.TRACK_TYPE_AUDIO) return@forEachIndexed
            for (i in 0 until group.length) {
                if (!group.isTrackSupported(i)) continue
                val format = group.getTrackFormat(i)
                val label = TrackMenus.audioLabel(format.label, format.language, format.channelCount, size + 1) { tag ->
                    Locale.forLanguageTag(tag).displayLanguage.ifBlank { tag }
                }
                add(MenuOption("$g:$i", label, group.isTrackSelected(i)))
            }
        }
    }

    /* ---------------- Ending ---------------- */

    private fun failed(error: PlaybackException) {
        if (recovering || stopped) return
        // A file this TV can't decode after all: once, the same title again with Direct Play off — and without Dolby Vision
        // when its decoder was what failed, here or on a stream that kept it.
        val dolbyVisionFailed = !dolbyVisionDropped && DirectPlayFallback.isDolbyVisionFailure(
            error.errorCode, (error as? androidx.media3.exoplayer.ExoPlaybackException)?.rendererFormat?.sampleMimeType,
        )
        if (session?.method == "directPlay" && !directPlayDropped && DirectPlayFallback.isDecodeFailure(error.errorCode)) {
            dropDirectPlay(withoutDolbyVision = dolbyVisionFailed)
            return
        }
        if (dolbyVisionFailed) {
            dropDirectPlay(withoutDolbyVision = true)
            return
        }
        val causes = generateSequence(error.cause) { it.cause }.toList()
        val http = causes.filterIsInstance<HttpDataSource.InvalidResponseCodeException>().firstOrNull()
        val request = causes.filterIsInstance<HttpDataSource.HttpDataSourceException>().firstOrNull()
        val reason = http?.responseBody?.let { runCatching { SnacksJson.parseToJsonElement(String(it, Charsets.UTF_8)).jsonObject["reason"]?.jsonPrimitive?.content }.getOrNull() }
        val action = Recovery.afterPlayerError(
            status = http?.responseCode,
            noAnswer = http == null && request != null,
            reason = reason,
        )
        when (action) {
            // The server restarted, forgot the session or stopped answering: carry on at the same point on a new session.
            Recovery.ErrorAction.Recreate -> {
                recover()
                return
            }
            Recovery.ErrorAction.Fail -> Unit
        }
        val message = when (http?.responseCode) {
            401 -> "Your sign-in ended. Choose your profile again."
            410 -> "This playback session ended on the server."
            503 -> "The server is busy preparing this title. Try again in a moment."
            else -> "Playback stopped: ${error.errorCodeName}."
        }
        _state.update { it.copy(error = message, starting = false) }
    }

    private fun sessionGone(error: ApiException) {
        if (Recovery.afterEnd(error.status, error.code, error.reason) == Recovery.Action.Recreate) {
            recover()
            return
        }
        player.playWhenReady = false
        _state.update { it.copy(error = "This playback session ended. ${error.message}") }
    }

    /**
     * The server restarted (or forgot the session) mid-film: what is buffered keeps playing while the player waits for the
     * server to answer, then a new session of the same title picks up at the same point (recovery.js). At most
     * [Recovery.MAX_RECREATES] times in a row.
     */
    private fun recover() {
        if (recovering || stopped) return
        val request = lastRequest ?: return
        if (!budget.take(System.currentTimeMillis())) {
            _state.update { it.copy(error = "Playback stopped: your Snacks server keeps ending this session.") }
            return
        }
        recovering = true
        val position = snapshot().positionSeconds
        // Paused stays paused on the new session.
        val resume = player.playWhenReady
        reporter?.stopReporting()
        refresh()
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            while (nudges.tryReceive().isSuccess) Unit
            val again = try {
                Recovery.reconnectAndCreate(graph.media, request, position, wait = { ms -> withTimeoutOrNull(ms) { nudges.receive() } }, create = ::createOnce)
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (error: Exception) {
                null
            }
            if (again == null) {
                recovering = false
                _state.update { it.copy(error = "Can't reach your Snacks server. Try again when it is back.") }
                return@launch
            }
            if (stopped) {
                recovering = false
                endLate(again)
                return@launch
            }
            session = again
            intendedStart = position
            subtitleId = keptOn(again, subtitleId)
            // A quality lock names a rung of the old session's ladder: the new session starts on Auto (keeping the quality
            // asked for and any slow-link cap, which the create carried), and the menus say so.
            if (choice.locked != null) {
                player.trackSelectionParameters = player.trackSelectionParameters.buildUpon().clearOverridesOfType(C.TRACK_TYPE_VIDEO).build()
                choice = choice.copy(auto = true, locked = null)
            }
            _state.update {
                it.copy(
                    subtitles = subtitleMenu(again.subtitleTracks),
                    method = again.method,
                )
            }
            qualityMenu()
            reporter = SessionReporter(graph.media, again, viewModelScope, graph.appScope, ::snapshot, ::sessionGone, graph.stateChanges::touch).also { it.start() }
            load((position * 1000).toLong())
            player.playWhenReady = resume
            recovering = false
            refresh()
        }
    }

    private fun ended() {
        // Autoplay on, an episode next and its Up Next not dismissed: the end starts it at once (its countdown may not
        // have had the time left, after a resume near the end). Dismissed, or nothing next: the player closes.
        if (autoplayNext && !endDismissed && session?.next != null && _state.value.playNext == null) {
            playNext()
            return
        }
        stop()
        _state.update { it.copy(finished = true) }
    }

    /** Ends the server session (once) and stops the player. Safe to call again. */
    fun stop() {
        if (stopped) return
        reporter?.end(snapshot())
        stopped = true
        graph.auth.playbackActive = false
        player.playWhenReady = false
    }

    override fun onCleared() {
        stop()
        player.removeListener(listener)
        player.release()
        PlayersAlive.count.decrementAndGet()
    }

    private companion object {
        const val TICK_MS = 500L
        /** A wait this soon after a seek is the seek's, not the link's. */
        const val SEEK_EXCUSE_MS = 2_000L
        const val NOTE_MS = 8_000L
        /** How often the cues showing are checked against the player's position. */
        const val CUE_TICK_MS = 50L
    }
}

/** The video players made and not yet released (each PlayerViewModel's own): none once the player screen has closed. */
object PlayersAlive {
    val count = java.util.concurrent.atomic.AtomicInteger()
}

/** The chosen-subtitle fetches under way (each PlayerViewModel's own): none once the player screen has closed. */
object SubtitleFetches {
    val running = java.util.concurrent.atomic.AtomicInteger()
}
