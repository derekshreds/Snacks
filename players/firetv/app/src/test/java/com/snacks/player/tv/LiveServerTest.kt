package com.snacks.player.tv

import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.CreateSessionRequest
import com.snacks.player.tv.api.DeviceProfileWire
import com.snacks.player.tv.api.HttpCore
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.MediaApi
import com.snacks.player.tv.api.ProgressRequest
import com.snacks.player.tv.api.ServerAddress
import com.snacks.player.tv.api.SnacksJson
import com.snacks.player.tv.api.newHttpClient
import com.snacks.player.tv.auth.AuthRepository
import com.snacks.player.tv.data.SearchModel
import com.snacks.player.tv.playback.MusicRules
import com.snacks.player.tv.playback.TrackMenus
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import okhttp3.Request
import org.junit.AfterClass
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.BeforeClass
import org.junit.Test
import java.io.File

/**
 * The client against a running Snacks server — only when SNACKS_LIVE_URL (e.g. http://127.0.0.1:7580) and
 * SNACKS_LIVE_STATE (the test server's state.json: `password`) are set; the normal unit run stays offline. Credentials are
 * read from the file and never printed. One sign-in per run, signed out at the end (no device row is left signed in).
 */
class LiveServerTest {

    companion object {
        private val url: String? = System.getenv("SNACKS_LIVE_URL")
        private val statePath: String? = System.getenv("SNACKS_LIVE_STATE")
        private const val USER = "household-adult"
        private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        private var auth: AuthRepository? = null
        private lateinit var media: MediaApi

        /** What the Fire TV (AFTDCT31) reports, as logged by the debug build. */
        private val FIRE_TV_PROFILE = """{"directPlay":{"containers":["mp4","mov","matroska","webm"],"videoCodecs":["h264","hevc","av1","vp9"],"audioCodecs":["aac","mp3","opus","flac","vorbis","ac3","eac3","ac4"]},"mse":{"videoCodecs":[{"codec":"h264","maxLevel":52},{"codec":"hevc","maxBitDepth":10},{"codec":"av1","maxBitDepth":10},{"codec":"vp9","maxBitDepth":10}],"audioCodecs":["aac","mp3","opus","flac","vorbis","ac3","eac3","ac4"]},"hdr":["hdr10","hlg"],"maxWidth":3840,"maxHeight":2160,"maxAudioChannels":8,"audioTrackSwitching":false}"""

        @BeforeClass
        @JvmStatic
        fun signIn() {
            if (url == null || statePath == null) return
            val password = SnacksJson.parseToJsonElement(File(statePath).readText()).jsonObject["password"]!!.jsonPrimitive.content
            val repository = AuthRepository(
                com.snacks.player.tv.api.AuthApi(HttpCore(newHttpClient())), MemoryStore(), scope, { "Snacks TV client test (JVM)" }, { "test" },
            )
            runBlocking {
                repository.connect(url)
                repository.signIn(USER, password)
                val profile = repository.state.value.profiles.first { it.username == USER }
                if (repository.state.value.active?.id != profile.id) repository.activate(profile.id, null)
            }
            auth = repository
            media = MediaApi(HttpCore(newHttpClient()), repository)
        }

        @AfterClass
        @JvmStatic
        fun signOut() {
            runBlocking { auth?.signOut()?.join() }
        }
    }

    private fun live() = assumeTrue("set SNACKS_LIVE_URL and SNACKS_LIVE_STATE to run against a server", auth != null)

    private val profile: DeviceProfileWire get() = SnacksJson.decodeFromString(DeviceProfileWire.serializer(), FIRE_TV_PROFILE)

    private fun firstMovie(titles: List<String> = emptyList()): Item = runBlocking {
        val movies = media.items("movie", "title", 0, 200).items.filter { it.available }
        titles.firstNotNullOfOrNull { wanted -> movies.firstOrNull { it.title == wanted } } ?: movies.first()
    }

    @Test
    fun browsingReadsTheServersRealAnswers() = runBlocking<Unit> {
        live()
        val home = media.home()
        assertTrue("Home has rows", home.rows.isNotEmpty())
        val movies = media.items("movie", "title", 0, 50)
        assertTrue(movies.total > 0 && movies.items.isNotEmpty())
        val movie = media.item(movies.items.first().id)
        assertEquals("movie", movie.type)
        val show = media.items("show", "title", 0, 50).items.firstOrNull { it.available }
        if (show != null) {
            val detail = media.item(show.id)
            assertTrue("a show lists its seasons", detail.seasons.isNotEmpty())
            val season = media.item(detail.seasons.first().id)
            assertTrue("a season lists its episodes", season.episodes.isNotEmpty())
        }
    }

    @Test
    fun aSessionWithTheFireTvProfileReportsAndEnds() = runBlocking<Unit> {
        live()
        val movie = firstMovie(listOf("Arrival"))
        val session = media.createSession(CreateSessionRequest(itemId = movie.id, startPositionSeconds = 0.0, profile = profile))
        try {
            assertTrue(session.method in setOf("directPlay", "directStream", "transcode"))
            assertTrue(session.heartbeatSeconds > 0)
            val answer = media.progress(session.sessionId, ProgressRequest(12.0, "playing"))
            assertTrue(answer?.expiresAt != null)
            media.progress(session.sessionId, ProgressRequest(12.5, "paused"))
            // The menus the player builds from this session.
            TrackMenus.subtitleOptions(session.subtitleTracks, null).also { assertEquals("Off", it.first().label) }
        } finally {
            media.endSession(session.sessionId, null)
        }
        // Ended: a report now is refused as the contract says.
        try {
            media.progress(session.sessionId, ProgressRequest(13.0, "playing"))
            throw AssertionError("an ended session took a report")
        } catch (error: ApiException) {
            assertTrue(error.status == 410 || error.status == 404)
        }
    }

    @Test
    fun anEpisodeSessionNamesTheNextEpisodeAndItsThumbnails() = runBlocking<Unit> {
        live()
        val show = media.items("show", "title", 0, 100).items.filter { it.available }.firstNotNullOfOrNull { candidate ->
            media.item(candidate.id).seasons.firstNotNullOfOrNull { season -> media.item(season.id).episodes.takeIf { it.size >= 2 } }
        }
        assumeTrue("the library has a season with two episodes", show != null)
        val first = show!!.first()
        val session = media.createSession(CreateSessionRequest(itemId = first.id, startPositionSeconds = 0.0, profile = profile))
        try {
            assertEquals("Up Next names the following episode", show[1].id, session.next?.id)
            session.trickplayUrl?.let { url ->
                try {
                    val manifest = media.trickplay(url)
                    assertTrue(manifest.sheets.isNotEmpty() && manifest.intervalSeconds > 0 && manifest.columns > 0)
                } catch (error: ApiException) {
                    assertTrue("thumbnails still being made answer 503", error.status == 503 || error.status == 404)
                }
            }
        } finally {
            media.endSession(session.sessionId, null)
        }
    }

    @Test
    fun aForcedTranscodeServesItsLadder() = runBlocking<Unit> {
        live()
        // A short Playback Matrix title, asked for at 480p: the server must re-encode it.
        val movie = firstMovie(listOf("Charlie Direct", "Delta Offset", "Alpha Irregular"))
        val session = media.createSession(CreateSessionRequest(itemId = movie.id, startPositionSeconds = 0.0, quality = "480", profile = profile))
        try {
            assertEquals("transcode", session.method)
            assertTrue("a transcode lists its rungs", session.variants.isNotEmpty())
            val base = auth!!.serverBase!!
            val master = fetch(ServerAddress.resolve(base, session.playbackUrl)).decodeToString()
            assertTrue(master.startsWith("#EXTM3U"))
            val variant = master.lines().first { it.isNotBlank() && !it.startsWith("#") }
            val variantUrl = resolveAgainst(ServerAddress.resolve(base, session.playbackUrl), variant)
            val playlist = fetch(variantUrl).decodeToString()
            val segment = playlist.lines().first { it.endsWith(".m4s") }
            val bytes = fetch(resolveAgainst(variantUrl, segment))
            assertTrue("the first segment has data", bytes.size > 1_000)
        } finally {
            media.endSession(session.sessionId, null)
        }
    }

    @Test
    fun theEventStreamOpensWithTheAccessToken() = runBlocking<Unit> {
        live()
        val request = Request.Builder()
            .url(auth!!.serverBase!!.trimEnd('/') + "/api/media/v1/events")
            .header("Authorization", "Bearer ${auth!!.accessToken()}")
            .build()
        newHttpClient().newCall(request).execute().use { response ->
            assertEquals(200, response.code)
            assertTrue(response.header("Content-Type")!!.startsWith("text/event-stream"))
            assertEquals(":ok", response.body!!.source().readUtf8Line())
        }
    }

    @Test
    fun searchAnswersInTheDesktopsGroups() = runBlocking<Unit> {
        live()
        val movie = firstMovie(listOf("Dune", "Arrival"))
        val page = media.search(movie.title, SearchModel.TYPES.joinToString(","), 20)
        val groups = SearchModel.visibleGroups(page)
        assertTrue("the movie is under Movies", groups.first { it.type == "movie" }.items.any { it.id == movie.id })
        assertEquals("groups come in the desktop's order", groups.map { it.type }, SearchModel.TYPES.filter { type -> groups.any { it.type == type } })
    }

    @Test
    fun preferencesChangeOnTheServerOneMemberAtATime() = runBlocking<Unit> {
        live()
        val before = media.preferences()
        try {
            val flipped = media.updatePreferences(buildJsonObject { put("autoplayNext", !before.autoplayNext) })
            assertEquals(!before.autoplayNext, flipped.autoplayNext)
            assertEquals("other members are left alone", before.subtitleMode, flipped.subtitleMode)
            assertEquals(!before.autoplayNext, media.preferences().autoplayNext)
            assertEquals("spa", media.updatePreferences(buildJsonObject { put("subtitleLanguage", "spa") }).subtitleLanguage)
            assertNull("a null language clears it", media.updatePreferences(buildJsonObject { put("subtitleLanguage", JsonNull) }).subtitleLanguage)
        } finally {
            media.updatePreferences(
                buildJsonObject {
                    put("autoplayNext", before.autoplayNext)
                    put("subtitleLanguage", before.subtitleLanguage?.let(::JsonPrimitive) ?: JsonNull)
                },
            )
        }
        assertEquals("restored", before, media.preferences())
    }

    @Test
    fun myListIsKeptOnTheServer() = runBlocking<Unit> {
        live()
        val movie = firstMovie(listOf("Arrival"))
        val before = media.item(movie.id).userState.inMyList
        try {
            val change = media.setInMyList(movie.id, !before)
            println("My List change names ${change.changed.map { it.id }}")
            change.changed.firstOrNull { it.id == movie.id }?.let { assertEquals(!before, it.userState.inMyList) }
            assertEquals(!before, media.item(movie.id).userState.inMyList)
        } finally {
            media.setInMyList(movie.id, before)
        }
        assertEquals("restored", before, media.item(movie.id).userState.inMyList)
    }

    @Test
    fun aMatchedTitleCarriesCastWithPortraitsAndEachPersonListsIt() = runBlocking<Unit> {
        live()
        val movie = media.item(firstMovie(listOf("Arrival")).id)
        assumeTrue("the library has a matched movie with cast", movie.cast.isNotEmpty())
        assertTrue("cast carry portraits", movie.cast.any { it.profile != null })
        val people = com.snacks.player.tv.data.Credits.castAndCrew(movie.cast, movie.crew)
        val lead = people.first { it.personId != null }
        val page = media.person(lead.personId!!)
        assertEquals(lead.name, page.person.name)
        assertTrue("the person page lists the title", page.items.any { it.id == movie.id })
        println("cast ${movie.cast.size}, crew ${movie.crew.size}, related ${movie.related.size}, about ${com.snacks.player.tv.data.Credits.about(movie).map { it.first }}")
    }

    @Test
    fun anAlbumListsItsTracksAndATrackStreams() = runBlocking<Unit> {
        live()
        val albums = media.items("album", "title", 0, 50).items.filter { it.available }
        assertTrue("the Music library has albums", albums.isNotEmpty())
        val album = media.item(albums.first().id)
        assertEquals("album", album.type)
        val (queue, start) = MusicRules.queue(album.tracks, null)
        assertTrue("an album lists playable tracks", queue.isNotEmpty() && start == 0)
        album.artist?.let { ref ->
            val artist = media.item(ref.id)
            assertEquals("artist", artist.type)
            assertTrue("an artist lists albums", (artist.albums + artist.appearsOn).isNotEmpty())
        }
        val track = queue.first()
        // What a TV that decodes everything common asks for (the original), and one that only takes AAC (a conversion).
        for (codecs in listOf(listOf("aac", "mp3", "flac", "opus", "vorbis", "alac"), listOf("aac"))) {
            val (type, head, status) = stream(ServerAddress.resolve(auth!!.serverBase!!, MusicRules.streamPath(track.id, codecs)))
            println("stream ${track.id} for $codecs: $status $type, $head bytes in the first range")
            assertTrue("audio for $codecs: $type", type.startsWith("audio/"))
            assertTrue("audio bytes for $codecs", head > 1_000)
        }
    }

    /** A ranged GET of a track (as ExoPlayer makes it): content type, how many of the first 64 KB arrived, status; 503 waits. */
    private suspend fun stream(target: String): Triple<String, Int, Int> {
        val client = newHttpClient()
        val deadline = System.currentTimeMillis() + 90_000
        while (true) {
            val request = Request.Builder().url(target)
                .header("Authorization", "Bearer ${auth!!.accessToken()}")
                .header("Range", "bytes=0-65535")
                .build()
            client.newCall(request).execute().use { response ->
                if (response.code == 200 || response.code == 206) {
                    val head = response.body!!.byteStream().readNBytes(65_536).size
                    return Triple(response.header("Content-Type") ?: "", head, response.code)
                }
                if (response.code != 503 || System.currentTimeMillis() > deadline) throw AssertionError("GET ${target.substringAfter("/api/media/v1/")}: ${response.code}")
                Thread.sleep((response.header("Retry-After")?.toLongOrNull() ?: 1).coerceIn(1, 10) * 1000)
            }
        }
    }

    /** GET with the bearer, retrying the server's `503 capacity` (a segment being made) after its Retry-After, up to 90 s. */
    private suspend fun fetch(target: String): ByteArray {
        val client = newHttpClient()
        val deadline = System.currentTimeMillis() + 90_000
        while (true) {
            val request = Request.Builder().url(target).header("Authorization", "Bearer ${auth!!.accessToken()}").build()
            client.newCall(request).execute().use { response ->
                if (response.code == 200) return response.body!!.bytes()
                if (response.code != 503 || System.currentTimeMillis() > deadline) throw AssertionError("GET ${target.substringAfter("/api/media/v1/")}: ${response.code}")
                Thread.sleep((response.header("Retry-After")?.toLongOrNull() ?: 1).coerceIn(1, 10) * 1000)
            }
        }
    }

    private fun resolveAgainst(playlistUrl: String, line: String): String =
        if (line.startsWith("http")) line else if (line.startsWith("/")) ServerAddress.resolve(auth!!.serverBase!!, line) else playlistUrl.substringBeforeLast('/') + "/" + line
}
