package com.snacks.player.tv

import androidx.compose.ui.text.font.FontWeight
import android.app.Application
import android.content.Context
import android.util.Log
import com.snacks.player.tv.data.DeviceSettings
import com.snacks.player.tv.data.KeyValueStore
import com.snacks.player.tv.data.RecentSearches
import com.snacks.player.tv.data.SettingsOptions
import com.snacks.player.tv.data.SettingsStore
import com.snacks.player.tv.playback.MusicController
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import coil.ImageLoader
import coil.ImageLoaderFactory
import coil.disk.DiskCache
import coil.memory.MemoryCache
import com.snacks.player.tv.api.AuthApi
import com.snacks.player.tv.api.EventStream
import com.snacks.player.tv.api.HttpCore
import com.snacks.player.tv.api.MediaApi
import com.snacks.player.tv.api.ServerEvent
import com.snacks.player.tv.api.newHttpClient
import com.snacks.player.tv.auth.AuthRepository
import com.snacks.player.tv.auth.DeviceIdentity
import com.snacks.player.tv.auth.TokenVault
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.withLock
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.Interceptor
import okhttp3.OkHttpClient
import okhttp3.Response

/**
 * One policy for the app's coroutines: a launch that fails with anything but its cancellation is logged (with its stack in
 * debug builds) and goes no further; it never takes the process down. Server and network failures are ApiExceptions, which
 * the screens turn into their error states before this is reached; what does reach it is a bug, to be seen in the log.
 */
object LaunchFailures {
    val handler = kotlinx.coroutines.CoroutineExceptionHandler { _, error -> note("a launch", error) }

    fun note(what: String, error: Throwable) {
        if (BuildConfig.DEBUG) Log.e("SnacksFailure", "$what failed", error) else Log.w("SnacksFailure", "$what failed: $error")
    }
}

/**
 * The app's few long-lived objects, built by hand (no DI framework). [store] keeps the sign-in (the Keystore-sealed
 * [TokenVault] on the TV; tests, which have no Keystore, pass one in memory).
 */
class AppGraph(app: Application, store: com.snacks.player.tv.auth.DeviceStore = TokenVault(app)) {
    /** Work that must outlive a screen: ending a playback session, signing out. */
    val appScope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate + LaunchFailures.handler)
    val http: OkHttpClient = newHttpClient()
    private val core = HttpCore(http)
    val auth = AuthRepository(AuthApi(core), store, appScope, { DeviceIdentity.name(app) }, DeviceIdentity::platform)
    val media = MediaApi(core, auth)

    /** Artwork needs the access token too, sent only to the connected server. */
    val imageClient: OkHttpClient = http.newBuilder().addInterceptor(ServerAuthInterceptor(auth)).build()

    /**
     * The chosen WebVTT (fetched by the app, drawn over the video): with the access token, and no read timeout, as the
     * desktop's fetch has none. The server holds the request while it converts the track, up to its own bound (minutes
     * on a large file); the fetch ends when the player leaves.
     */
    val subtitleClient: OkHttpClient = imageClient.newBuilder().readTimeout(0, java.util.concurrent.TimeUnit.SECONDS).callTimeout(0, java.util.concurrent.TimeUnit.SECONDS).build()

    /** `session.ended` and other events for the screens (auth.revoked is handled here). */
    val serverEvents = MutableSharedFlow<ServerEvent>(extraBufferCapacity = 16)

    private val events = EventStream(http, auth, appScope) { event, token ->
        auth.onServerEvent(event, token)
        serverEvents.tryEmit(event)
    }

    /** Titles a page changed (My List, watched, hidden, played), for the screens under it. */
    val stateChanges = UserStateChanges()

    /** A title's My List and watched, written to the server one at a time in the order pressed. */
    val stateWrites = StateWrites(appScope) { auth.state.value.active?.id }

    /** The screens a profile left for the profile picker, for its Cancel. */
    val leftScreens = com.snacks.player.tv.ui.LeftScreens()

    /** Device-local strings (settings, recent searches); nothing secret. */
    val local: KeyValueStore = PreferencesStore(app)

    private val settingsStore = SettingsStore(local)
    private val _settings = MutableStateFlow(settingsStore.load())

    /** What this TV keeps for itself: default quality, subtitle look, reduced motion, text size. */
    val settings: StateFlow<DeviceSettings> = _settings.asStateFlow()

    fun updateSettings(change: (DeviceSettings) -> DeviceSettings) {
        val next = SettingsOptions.sanitize(change(_settings.value))
        settingsStore.save(next)
        _settings.value = next
    }

    /** Recent searches of the active profile. */
    fun recentSearches(): RecentSearches = RecentSearches(local, "search.recent.${auth.state.value.active?.id ?: 0}")

    /** Album playback, app-wide. */
    val music = MusicController(app, media, { auth.serverBase }, auth::currentAccessToken, appScope)

    init {
        // The event stream is open while a profile is active, reopened when the profile changes; music stops with the profile.
        appScope.launch {
            auth.state.map { it.active?.id }.distinctUntilChanged().collect { id ->
                events.stop()
                music.stop()
                if (id != null) events.start()
            }
        }
    }
}

/**
 * What changed about titles on one screen, for the screens under it to show at once (a title taken off My List on its page
 * is gone from the My List grid behind it; a card's progress follows Mark watched; Home's Continue watching and hero follow
 * a playback): each title's latest state as the server answered it, and a count of changes the screens below follow.
 */
class UserStateChanges {
    private class Noted(val state: com.snacks.player.tv.api.UserState, val at: Long)

    private val latest = java.util.concurrent.ConcurrentHashMap<Int, Noted>()
    private val _version = MutableStateFlow(0L)
    val version: StateFlow<Long> = _version.asStateFlow()

    /** The server's answer to a change ([com.snacks.player.tv.api.StateChange.changed]). */
    fun note(changed: List<com.snacks.player.tv.api.ChangedState>) {
        val at = _version.value + 1
        changed.forEach { latest[it.id] = Noted(it.userState, at) }
        _version.value = at
    }

    /** Something changed that only the server can tell (a playback ended: positions moved). */
    fun touch() {
        _version.value = _version.value + 1
    }

    fun stateOf(id: Int): com.snacks.player.tv.api.UserState? = latest[id]?.state

    /**
     * A reload asked for at [asked] ([version] then) has answered: what was noted before it is in the server's answer now
     * (confirmed, or changed since by the server), so it is never applied again over newer server state.
     */
    fun settled(asked: Long) {
        latest.entries.removeIf { it.value.at <= asked }
    }
}

/**
 * A title's state written to the server from a toggle (My List, watched): one write at a time, in the order pressed, on
 * the app's scope, so a page closed meanwhile still sends what was pressed on it (two sent together could reach the server
 * the other way round). A toggle pressed again before its answer asks for the opposite of what its last press asked for,
 * not of what the server last said, so the server ends as the count of presses says. What a screen shows still changes
 * only with the server's answers.
 */
class StateWrites(private val scope: CoroutineScope, private val profile: () -> Int?) {
    private val lock = kotlinx.coroutines.sync.Mutex()

    /** Per toggle: what its presses ask for, and how many of their writes are still on their way (main thread only). */
    private val asked = HashMap<String, Boolean>()
    private val waiting = HashMap<String, Int>()

    /**
     * A press of the toggle [key] while its screen shows [shown]: [write] sends the state it asks for, in turn. A write that
     * fails goes to [failed] (the screen then shows the server's state), and the next press asks from what is shown.
     */
    fun toggle(key: String, shown: Boolean, write: suspend (Boolean) -> Unit, failed: (com.snacks.player.tv.api.ApiException) -> Unit) {
        val who = profile()
        // (Each profile's own: another profile's presses never decide what this one asks for.)
        val slot = "$who/$key"
        val wanted = !(asked[slot] ?: shown)
        asked[slot] = wanted
        waiting[slot] = (waiting[slot] ?: 0) + 1
        scope.launch {
            try {
                // (Pressed for another profile than the one in now: never written to this one.)
                lock.withLock { if (profile() == who) write(wanted) }
            } catch (error: com.snacks.player.tv.api.ApiException) {
                asked.remove(slot)
                failed(error)
            } finally {
                val left = (waiting[slot] ?: 1) - 1
                if (left > 0) waiting[slot] = left else {
                    waiting.remove(slot)
                    asked.remove(slot)
                }
            }
        }
    }
}

/** SharedPreferences as a [KeyValueStore]. */
private class PreferencesStore(context: Context) : KeyValueStore {
    private val prefs = context.getSharedPreferences("snacks_local", Context.MODE_PRIVATE)
    override fun get(key: String): String? = prefs.getString(key, null)
    override fun set(key: String, value: String?) {
        prefs.edit().apply { if (value == null) remove(key) else putString(key, value) }.apply()
    }
}

private class ServerAuthInterceptor(private val auth: AuthRepository) : Interceptor {
    override fun intercept(chain: Interceptor.Chain): Response {
        val request = chain.request()
        val base = auth.serverBase?.toHttpUrlOrNull()
        val token = auth.currentAccessToken()
        val url = request.url
        if (base == null || token == null || url.scheme != base.scheme || url.host != base.host || url.port != base.port) {
            return chain.proceed(request)
        }
        return chain.proceed(request.newBuilder().header("Authorization", "Bearer $token").build())
    }
}

class SnacksApp : Application(), ImageLoaderFactory {

    lateinit var graph: AppGraph
        private set

    override fun onCreate() {
        super.onCreate()
        graph = AppGraph(this)
        // Off the main thread before any screen needs them: the image loader (its caches and client) and Inter's
        // typefaces, which Home's first frame otherwise built on the main thread (a frozen spinner on the TV).
        graph.appScope.launch(Dispatchers.Default) {
            runCatching { coil.Coil.imageLoader(this@SnacksApp) }
            runCatching {
                val resolver = androidx.compose.ui.text.font.createFontFamilyResolver(this@SnacksApp)
                listOf(FontWeight.Normal, FontWeight.Medium, FontWeight.SemiBold, FontWeight.Bold, FontWeight.ExtraBold)
                    .forEach { resolver.resolve(com.snacks.player.tv.ui.Inter, it) }
            }
        }
    }

    /**
     * Small caches: the TV has 1.7 GB of RAM for everything. Opaque artwork decodes as RGB_565. Built once (Coil keeps it),
     * after the WebP warm-up ([WebpWarmUp]): no decode of the loader's can come before it.
     */
    override fun newImageLoader(): ImageLoader {
        WebpWarmUp.ensure()
        return ImageLoader.Builder(this)
            .okHttpClient(graph.imageClient)
            .memoryCache { MemoryCache.Builder(this).maxSizePercent(0.12).build() }
            .diskCache { DiskCache.Builder().directory(cacheDir.resolve("artwork")).maxSizeBytes(96L * 1024 * 1024).build() }
            .allowRgb565(true)
            .allowHardware(!PerfSwitches.noHardware)
            .crossfade(true)
            .build()
    }
}
