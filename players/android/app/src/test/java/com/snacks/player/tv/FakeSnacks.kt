package com.snacks.player.tv

import com.snacks.player.tv.api.AuthApi
import com.snacks.player.tv.api.HttpCore
import com.snacks.player.tv.api.newHttpClient
import com.snacks.player.tv.auth.AuthRepository
import com.snacks.player.tv.auth.DeviceStore
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.TimeZone
import java.util.concurrent.CopyOnWriteArrayList

/** The device store in memory (the TV seals secrets with the Keystore; the rules around it are what is tested). */
class MemoryStore : DeviceStore {
    private val values = HashMap<String, Any>()
    override fun putSecret(name: String, value: String?) = put("secret:$name", value)
    override fun secret(name: String): String? = values["secret:$name"] as String?
    override fun putString(name: String, value: String?) = put(name, value)
    override fun string(name: String): String? = values[name] as String?
    override fun putInt(name: String, value: Int?) = put(name, value)
    override fun int(name: String): Int? = values[name] as Int?
    private fun put(name: String, value: Any?) {
        if (value == null) values.remove(name) else values[name] = value
    }
}

/**
 * A Snacks player API on MockWebServer: sign-in, profiles, tokens, sign-out, Home and the event stream, with a clock the
 * tests move. Answers follow the server's contract (the controllers under MediaServer/Api); every request is recorded.
 */
class FakeSnacks : Dispatcher() {

    class Seen(val method: String, val path: String, val authorization: String?, val body: String)

    val server = MockWebServer().also { it.dispatcher = this }
    val base: String get() = server.url("/").toString()
    val seen = CopyOnWriteArrayList<Seen>()

    @Volatile var clock = 1_763_666_100_000L
    var tokenLifetimeMs = 12 * 3_600_000L
    var householdScoped = true
    var users = listOf(user(1, "adult", "Adult", pin = false), user(2, "kid", "Kid", pin = true))
    var signedInUser = 1
    /** PINs by profile (the PIN profiles of [users]); none checked when empty. */
    var pins: Map<Int, String> = emptyMap()
    /** Answers for the next `auth/token` calls, in order (then the normal mint). */
    val tokenAnswers = ArrayDeque<MockResponse>()

    /** While set, the normal mint of `auth/token` waits for it (a test's slow server). */
    @Volatile var tokenGate: java.util.concurrent.CountDownLatch? = null
    var home: (Seen) -> MockResponse = { json(200, """{"featured":[],"rows":[]}""") }
    var eventStream = ":ok\n\n"
    /** Requests answered so far (the event stream's reconnections aside): the app is quiet when this stops moving. */
    val answered = java.util.concurrent.atomic.AtomicInteger()

    /** The library's answers (titles, people, search, playback, artwork): null, or no hook, is a 404. */
    var media: ((Seen) -> MockResponse?)? = null
    private var minted = 1

    fun requests(path: String): List<Seen> = seen.filter { it.path.substringBefore('?') == path }

    override fun dispatch(request: RecordedRequest): MockResponse {
        val seenNow = Seen(request.method ?: "", request.path ?: "", request.getHeader("Authorization"), request.body.readUtf8())
        seen += seenNow
        if (!seenNow.path.startsWith("/api/media/v1/events")) answered.incrementAndGet()
        val path = seenNow.path.substringBefore('?')
        return when (path) {
            "/api/media/v1/server" -> json(200, """{"name":"Fake Snacks","version":"3.0.0","apiVersion":1,"mediaServer":{"accountsConfigured":true,"householdProfiles":true}}""")
            "/api/media/v1/auth/login" -> {
                val who = users.first { it.contains("\"id\":$signedInUser,") }
                val pin = who.contains("\"hasPin\":true")
                val access = if (pin) "null" else "\"snpa_1\""
                val expires = if (pin) "null" else "\"${iso(clock + tokenLifetimeMs)}\""
                json(200, """{"refreshToken":"snpr_device1","accessToken":$access,"expiresAt":$expires,"user":$who,"householdScoped":$householdScoped}""")
            }
            "/api/media/v1/auth/token" -> tokenAnswers.removeFirstOrNull() ?: run {
                // (A test holding the answer while it presses keys: a profile coming in slowly.)
                tokenGate?.await(10, java.util.concurrent.TimeUnit.SECONDS)
                val profileId = Regex("\"profileId\":(\\d+)").find(seenNow.body)?.groupValues?.get(1)?.toInt() ?: signedInUser
                val who = users.first { it.contains("\"id\":$profileId,") }
                // A PIN profile's token needs its PIN ([pins]), as the server asks for it.
                val pin = pins[profileId]
                if (pin != null && !seenNow.body.contains("\"renew\"")) {
                    val given = Regex("\"pin\":\"(\\d+)\"").find(seenNow.body)?.groupValues?.get(1)
                    if (given == null) return json(403, """{"error":"pin_required","message":"Enter the PIN."}""")
                    if (given != pin) return json(403, """{"error":"pin_incorrect","message":"That PIN is not right."}""")
                }
                minted++
                json(200, """{"accessToken":"snpa_$minted","expiresAt":"${iso(clock + tokenLifetimeMs)}","user":$who}""")
            }
            "/api/media/v1/profiles" -> json(200, """{"items":[${users.joinToString(",")}]}""")
            "/api/media/v1/auth/logout" -> MockResponse().setResponseCode(204)
            "/api/media/v1/home" -> home(seenNow)
            "/api/media/v1/events" -> MockResponse().setResponseCode(200).setHeader("Content-Type", "text/event-stream").setBody(eventStream)
            else -> media?.invoke(seenNow) ?: json(404, """{"error":"not_found","message":"Not found."}""")
        }
    }

    /** A repository signed in to this server ([signedInUser]), like the app's. */
    fun repository(scope: CoroutineScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)): Pair<AuthRepository, MemoryStore> {
        val store = MemoryStore()
        val repository = AuthRepository(AuthApi(HttpCore(newHttpClient())), store, scope, { "Test TV" }, { "test" }, now = { clock })
        return repository to store
    }

    fun close() = server.shutdown()

    companion object {
        fun user(id: Int, username: String, name: String, pin: Boolean, pinLength: Int? = null) =
            """{"id":$id,"username":"$username","displayName":"$name","hasPin":$pin,${pinLength?.let { "\"pinLength\":$it," } ?: ""}"restricted":false,"avatar":{"color":"#336699","initials":"${name.take(1)}"}}"""

        fun json(code: Int, body: String): MockResponse =
            MockResponse().setResponseCode(code).setHeader("Content-Type", "application/json").setBody(body)

        fun iso(epochMs: Long): String = SimpleDateFormat("yyyy-MM-dd'T'HH:mm:ss.SSS'Z'", Locale.US)
            .apply { timeZone = TimeZone.getTimeZone("UTC") }
            .format(Date(epochMs))
    }
}
