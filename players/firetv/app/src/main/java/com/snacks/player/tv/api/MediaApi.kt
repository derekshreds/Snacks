package com.snacks.player.tv.api

import com.snacks.player.tv.playback.ProgressRules
import kotlinx.serialization.DeserializationStrategy
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import java.util.TimeZone

/** Where the access-token routes get their server and token from (the auth repository). */
interface AccessTokens {
    /** `http://host:port/`, or null when no server is connected. */
    val serverBase: String?

    /** The active profile's access token, renewed first when it is about to expire; throws a 401 [ApiException] when there is none. */
    suspend fun accessToken(): String

    /** After a 401 with [stale]: a fresh token (one silent re-mint, non-PIN profiles only), or null. */
    suspend fun recover(stale: String): String?
}

/** The access-token routes the prototype uses: Home, lists, details and playback sessions. */
class MediaApi(private val http: HttpCore, private val tokens: AccessTokens) {

    private val sessionId = Regex("^[A-Za-z0-9_-]{8,128}$")
    private val timeZone = Regex("^[A-Za-z0-9_+\\-/]{1,64}$")

    private suspend fun <T> call(
        method: String,
        path: String,
        query: List<Pair<String, String>> = emptyList(),
        json: String? = null,
        reader: DeserializationStrategy<T>?,
    ): T? {
        val base = tokens.serverBase ?: throw ApiException(401, "unauthorized", "Connect to a Snacks server first.")
        val builder = ((base.trimEnd('/') + "/api/media/v1/" + path).toHttpUrlOrNull()
            ?: throw ApiException(0, "unreachable", "That isn't a server address this app can use.")).newBuilder()
        for ((name, value) in query) builder.addQueryParameter(name, value)
        val url = builder.build()
        val body = json?.let { http.jsonBody(it) }
        val token = tokens.accessToken()
        return try {
            http.send(method, url, token, body, reader)
        } catch (error: ApiException) {
            if (error.status != 401) throw error
            val fresh = tokens.recover(token) ?: throw error
            http.send(method, url, fresh, body, reader)
        }
    }

    suspend fun home(): HomePage {
        val zone = TimeZone.getDefault().id
        val query = if (timeZone.matches(zone)) listOf("tz" to zone) else emptyList()
        return call("GET", "home", query, reader = HomePage.serializer())!!
    }

    /** A library page; [filters] are the grid's chips (genre, decade, watched, inMyList). */
    suspend fun items(type: String, sort: String, skip: Int, take: Int, filters: List<Pair<String, String>> = emptyList()): ItemsPage =
        call(
            "GET", "items",
            listOf("type" to type, "sort" to sort, "skip" to skip.toString(), "take" to take.coerceIn(1, 200).toString()) + filters,
            reader = ItemsPage.serializer(),
        )!!

    suspend fun item(id: Int): Item = call("GET", "items/$id", reader = Item.serializer())!!

    /** A grid's titles by first letter, sorted by title, with [filters] (the grid's own): where each letter starts. */
    suspend fun itemsIndex(type: String, filters: List<Pair<String, String>> = emptyList()): LetterIndex =
        call("GET", "items/index", listOf("type" to type, "sort" to "title") + filters, reader = LetterIndex.serializer())!!

    /** The libraries this profile may see (the grids' Library filter). */
    suspend fun libraries(): LibrariesPage = call("GET", "libraries", reader = LibrariesPage.serializer())!!

    /** A person and their titles in this library (`GET people/{id}`). */
    suspend fun person(id: Int): PersonPage = call("GET", "people/$id", reader = PersonPage.serializer())!!

    suspend fun search(query: String, types: String = "movie,show,episode", take: Int = 10): SearchPage =
        call("GET", "search", listOf("q" to query.take(200), "types" to types, "take" to take.coerceIn(1, 50).toString()), reader = SearchPage.serializer())!!

    suspend fun preferences(): Preferences = call("GET", "me/preferences", reader = Preferences.serializer())!!

    /**
     * `PUT /me/preferences` with only the members to change (a null language clears it: written as JSON null, which the
     * shared encoder would leave out) → the full preferences.
     */
    suspend fun updatePreferences(changes: JsonObject): Preferences =
        call("PUT", "me/preferences", json = changes.toString(), reader = Preferences.serializer())!!

    /** My List: `PUT /items/{id}/state { inMyList }` → the StateChange. */
    suspend fun setInMyList(id: Int, inMyList: Boolean): StateChange =
        call("PUT", "items/$id/state", json = buildJsonObject { put("inMyList", inMyList) }.toString(), reader = StateChange.serializer())!!

    /** Marks a movie, episode, season or show (its episodes) watched or unwatched: `POST|DELETE /items/{id}/watched`. */
    suspend fun setWatched(id: Int, watched: Boolean): StateChange =
        call(if (watched) "POST" else "DELETE", "items/$id/watched", reader = StateChange.serializer()) ?: StateChange()

    /** Hides a title from Continue watching until it is played again: `DELETE /me/continue/{id}`. */
    suspend fun hideFromContinue(id: Int): StateChange = call("DELETE", "me/continue/$id", reader = StateChange.serializer())!!

    /** A track listened to long enough counts as a play: `POST /items/{id}/played { secondsPlayed }`. */
    suspend fun trackPlayed(id: Int, secondsPlayed: Int) {
        call("POST", "items/$id/played", json = buildJsonObject { put("secondsPlayed", secondsPlayed) }.toString(), reader = StateChange.serializer())
    }

    /** Anonymous `GET /server` against the connected server (the recovery's "is it back?" probe). */
    suspend fun serverAnswers(): Boolean {
        val base = tokens.serverBase ?: return false
        return try {
            http.send("GET", (base.trimEnd('/') + "/api/media/v1/server").toHttpUrlOrNull() ?: return false, null, null, ServerInfo.serializer()) != null
        } catch (error: ApiException) {
            false
        }
    }

    /** A session's trickplay manifest (`trickplayUrl`, server-relative); 503 while it is still being made. */
    suspend fun trickplay(url: String): TrickplayManifest {
        val path = url.substringAfter("/api/media/v1/", missingDelimiterValue = url).trimStart('/')
        return call("GET", path, reader = TrickplayManifest.serializer())!!
    }

    /**
     * `PATCH /playback/sessions/{id}` (another quality, a bitrate cap, the position): the answer is the session as it now
     * is, which may be a replacement with another id. [body] is sent as is, so an explicit null (lifting a cap) stays.
     */
    suspend fun patchSession(id: String, body: kotlinx.serialization.json.JsonObject): PlaybackSession {
        if (!sessionId.matches(id)) throw ApiException(0, "bad_session", "The server sent a playback session this app can't use.")
        return call("PATCH", "playback/sessions/$id", json = body.toString(), reader = PlaybackSession.serializer())!!
    }

    suspend fun createSession(request: CreateSessionRequest): PlaybackSession =
        call("POST", "playback/sessions", json = SnacksJson.encodeToString(CreateSessionRequest.serializer(), request), reader = PlaybackSession.serializer())!!

    suspend fun progress(id: String, report: ProgressRequest): ProgressAnswer? {
        if (!sessionId.matches(id)) throw ApiException(0, "bad_session", "The server sent a playback session this app can't use.")
        return call("POST", "playback/sessions/$id/progress", json = SnacksJson.encodeToString(ProgressRequest.serializer(), report), reader = ProgressAnswer.serializer())
    }

    /** Ends the session (204); `positionSeconds` saves the final position when given. */
    suspend fun endSession(id: String, positionSeconds: Double?) {
        if (!sessionId.matches(id)) throw ApiException(0, "bad_session", "The server sent a playback session this app can't use.")
        val query = positionSeconds?.let { listOf("positionSeconds" to ProgressRules.formatSeconds(it)) } ?: emptyList()
        call<Unit>("DELETE", "playback/sessions/$id", query, reader = null)
    }
}
