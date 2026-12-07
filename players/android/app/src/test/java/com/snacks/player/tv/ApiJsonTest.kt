package com.snacks.player.tv

import com.snacks.player.tv.api.ApiErrorBody
import com.snacks.player.tv.api.CreateSessionRequest
import com.snacks.player.tv.api.DeviceProfileWire
import com.snacks.player.tv.api.DirectPlayWire
import com.snacks.player.tv.api.HomePage
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.LoginResponse
import com.snacks.player.tv.api.MseWire
import com.snacks.player.tv.api.PlaybackSession
import com.snacks.player.tv.api.ProgressAnswer
import com.snacks.player.tv.api.SnacksJson
import com.snacks.player.tv.api.TokenRequest
import com.snacks.player.tv.data.Catalog
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ApiJsonTest {

    private val home = """
        {
          "featured": [{ "id": 7, "type": "movie", "title": "Dune: Part Two", "sortTitle": "dune part two", "year": 2024,
            "genres": ["Science Fiction"], "artwork": { "poster": "/api/media/v1/artwork/aa", "backdrop": null, "logo": null,
            "thumb": null, "colors": null, "sizes": { "poster": { "width": 500, "height": 750 }, "backdrop": null, "logo": null, "thumb": null } },
            "badges": ["4K", "HDR10"], "addedAt": "2025-11-01T10:00:00.000Z", "available": true,
            "userState": { "positionSeconds": 71, "completed": false, "inMyList": false, "playCount": 0, "lastPlayedAt": null,
              "leafCount": null, "watchedLeafCount": null, "newLeafCount": null },
            "overview": "Paul joins the Fremen.", "playTarget": { "itemId": 7, "label": "Resume", "positionSeconds": 71, "durationSeconds": 9960 },
            "previewUrl": null, "someFutureMember": { "x": 1 } }],
          "rows": [
            { "id": "continue", "title": "Continue watching", "kind": "continue", "layout": "rail", "priority": 100, "landing": true,
              "reason": { "kind": "continue", "text": null, "anchorItemId": null, "source": "rules" }, "tags": null,
              "items": [
                { "id": 7, "type": "movie", "title": "Dune: Part Two", "sortTitle": "dune", "genres": [], "artwork": {}, "badges": [],
                  "userState": { "positionSeconds": 71, "durationSeconds": 9960 }, "evidenceFrom": "featured" },
                { "id": 31, "type": "episode", "title": "Infected", "sortTitle": "infected", "index": 3, "parentIndex": 1,
                  "grandparent": { "id": 30, "type": "show", "title": "The Last of Us", "artwork": {} },
                  "genres": [], "artwork": { "thumb": "/api/media/v1/artwork/bb" }, "badges": [], "userState": { "positionSeconds": 1274 } }
              ] },
            { "id": "recent-albums", "title": "Recently added music", "kind": "squares", "items": [
                { "id": 90, "type": "album", "title": "An album", "sortTitle": "album", "genres": [], "artwork": {}, "badges": [], "userState": {} } ] },
            { "id": "recent-movies", "title": "Recently added movies", "kind": "posters", "items": [] }
          ]
        }
    """.trimIndent()

    @Test
    fun homeParsesAndIgnoresMembersItDoesNotKnow() {
        val page = SnacksJson.decodeFromString(HomePage.serializer(), home)
        assertEquals(1, page.featured.size)
        assertEquals("Resume", page.featured[0].playTarget?.label)
        assertEquals(71.0, page.featured[0].userState.positionSeconds, 0.0)
        assertEquals(3, page.rows.size)
        assertEquals("The Last of Us", page.rows[0].items[1].grandparent?.title)
    }

    @Test
    fun theTvShowsVideoRowsOnly() {
        val page = SnacksJson.decodeFromString(HomePage.serializer(), home)
        val rows = Catalog.videoRows(page)
        assertEquals(listOf("continue"), rows.map { it.id })
    }

    @Test
    fun aRepeatedCardBorrowsTheEvidenceOfItsFirstCard() {
        val page = SnacksJson.decodeFromString(HomePage.serializer(), home)
        val repeated = page.rows[0].items[0]
        assertNull(repeated.overview)
        val filled = Catalog.withEvidence(repeated, page)
        assertEquals("Paul joins the Fremen.", filled.overview)
        assertEquals(7, filled.playTarget?.itemId)
    }

    @Test
    fun aShowDetailCarriesItsSeasonsAndNextEpisode() {
        val json = """
            { "id": 30, "type": "show", "title": "The Last of Us", "sortTitle": "last of us", "genres": ["Drama"], "artwork": {},
              "badges": [], "userState": { "positionSeconds": 0, "leafCount": 9, "watchedLeafCount": 2 }, "overview": "…",
              "status": "Returning Series",
              "seasons": [ { "id": 41, "type": "season", "title": "Season 1", "sortTitle": "s1", "index": 1, "genres": [], "artwork": {}, "badges": [], "userState": {} } ],
              "nextEpisode": { "id": 31, "type": "episode", "title": "Infected", "sortTitle": "i", "index": 3, "parentIndex": 1, "genres": [],
                "artwork": {}, "badges": [], "userState": { "positionSeconds": 1274, "completed": false } },
              "cast": [ { "personId": 5, "name": "Pedro Pascal", "character": "Joel", "profile": null } ], "crew": [], "trailers": [], "related": [] }
        """.trimIndent()
        val show = SnacksJson.decodeFromString(Item.serializer(), json)
        assertEquals(1, show.seasons.single().index)
        assertEquals(31, show.nextEpisode?.id)
        assertEquals(1274.0, show.nextEpisode!!.userState.positionSeconds, 0.0)
        assertEquals("Pedro Pascal", show.cast.single().name)
    }

    @Test
    fun aSessionParsesWithItsTracks() {
        val json = """
            { "sessionId": "ps_0123456789abcdef", "itemId": 7, "versionId": 12, "method": "directStream",
              "playbackUrl": "/api/media/v1/playback/sessions/ps_0123456789abcdef/master.m3u8", "mimeType": "application/vnd.apple.mpegurl",
              "durationSeconds": 9960.0, "startPositionSeconds": 71.0,
              "variants": [ { "id": "orig", "label": "Original · 4K HDR10", "height": 2160, "bitrate": 25000000, "codec": "hevc", "hdr": "hdr10", "quality": "original" } ],
              "audioTracks": [ { "index": 1, "label": "English · 5.1", "language": "eng", "codec": "eac3", "channels": 6, "selected": true, "inPlaylist": true } ],
              "subtitleTracks": [
                { "id": "e3", "label": "English", "language": "eng", "forced": false, "imageBased": false, "selected": false, "url": "/api/media/v1/playback/sessions/ps_0123456789abcdef/subtitles/e3.vtt" },
                { "id": "e4", "label": "English (PGS)", "language": "eng", "forced": false, "imageBased": true, "selected": false, "url": null, "codec": "hdmv_pgs_subtitle" } ],
              "chapters": [], "markers": { "introStartSeconds": null, "introEndSeconds": null, "creditsStartSeconds": 9500.0 },
              "trickplayUrl": null, "next": null, "heartbeatSeconds": 10, "expiresAt": "2025-11-20T19:16:00.000Z", "leaseSeconds": 60,
              "serverTime": "2025-11-20T19:15:00.000Z", "transcode": { "reason": "audio codec eac3 not supported", "nodes": [], "limitedBy": null },
              "firstFrameSeconds": 0 }
        """.trimIndent()
        val session = SnacksJson.decodeFromString(PlaybackSession.serializer(), json)
        assertEquals("directStream", session.method)
        assertEquals(71.0, session.startPositionSeconds, 0.0)
        assertEquals(9500.0, session.markers.creditsStartSeconds!!, 0.0)
        assertTrue(session.subtitleTracks[1].imageBased)
        assertNull(session.subtitleTracks[1].url)
        assertEquals(6, session.audioTracks.single().channels)
    }

    @Test
    fun errorEnvelopesParse() {
        val error = SnacksJson.decodeFromString(ApiErrorBody.serializer(), """{ "error": "pin_invalid", "message": "Wrong PIN.", "retryAfterSeconds": 30 }""")
        assertEquals("pin_invalid", error.error)
        assertEquals(30, error.retryAfterSeconds)
    }

    @Test
    fun aPinProfilesSignInHasNoAccessToken() {
        val json = """{ "refreshToken": "snpr_x", "accessToken": null, "expiresAt": null, "householdScoped": true,
            "user": { "id": 2, "username": "kid", "displayName": "Kid", "hasPin": true, "restricted": true, "avatar": { "color": "#ff8800", "initials": "K" } } }"""
        val login = SnacksJson.decodeFromString(LoginResponse.serializer(), json)
        assertNull(login.accessToken)
        assertTrue(login.user.hasPin)
        assertEquals("Kid", login.user.name)
    }

    @Test
    fun requestsLeaveOutNullMembers() {
        val token = SnacksJson.encodeToString(TokenRequest.serializer(), TokenRequest("snpr_x", profileId = 3))
        val keys = SnacksJson.parseToJsonElement(token).jsonObject.keys
        assertEquals(setOf("refreshToken", "profileId"), keys)
    }

    @Test
    fun aResumeCreateSendsNoStartPosition() {
        val profile = DeviceProfileWire(DirectPlayWire(listOf("mp4"), listOf("h264"), listOf("aac")), MseWire(emptyList(), listOf("aac")), emptyList(), 1920, 1080, 2, false)
        val resume = SnacksJson.parseToJsonElement(SnacksJson.encodeToString(CreateSessionRequest.serializer(), CreateSessionRequest(itemId = 7, profile = profile))).jsonObject
        assertFalse("startPositionSeconds" in resume.keys)
        assertEquals("\"auto\"", resume["quality"].toString())
        val fromStart = SnacksJson.parseToJsonElement(SnacksJson.encodeToString(CreateSessionRequest.serializer(), CreateSessionRequest(itemId = 7, startPositionSeconds = 0.0, profile = profile))).jsonObject
        assertEquals("0.0", fromStart["startPositionSeconds"].toString())
    }

    /** A watched change's answer: the show's next episode when the server sends it, null when caught up, else "not sent". */
    @Test
    fun aStateChangeCarriesTheShowsNextEpisodeWhenSent() {
        val changed = """"changed": [ { "id": 101, "userState": { "completed": false } }, { "id": 102, "userState": { "completed": false } } ], "truncated": false"""
        val next = SnacksJson.decodeFromString(com.snacks.player.tv.api.StateChange.serializer(), """{ $changed, "nextEpisode": { "id": 101, "title": "One", "parentIndex": 1, "index": 1 } }""")
        assertEquals(101, next.nextEpisode?.id)
        assertEquals(listOf(101, 102), next.changed.map { it.id })
        val caughtUp = SnacksJson.decodeFromString(com.snacks.player.tv.api.StateChange.serializer(), """{ $changed, "nextEpisode": null }""")
        assertNull(caughtUp.nextEpisode)
        val notSent = SnacksJson.decodeFromString(com.snacks.player.tv.api.StateChange.serializer(), """{ $changed }""")
        assertTrue(notSent.nextEpisode === com.snacks.player.tv.api.StateChange.NEXT_NOT_SENT)
    }

    @Test
    fun aProgressAnswerSaysWhetherItStored() {
        val answer = SnacksJson.decodeFromString(ProgressAnswer.serializer(), """{ "expiresAt": "2025-11-20T19:16:00.000Z", "serverTime": "2025-11-20T19:15:00.000Z", "stored": true, "lastPlayedAt": "2025-11-20T19:15:00.000Z" }""")
        assertEquals(true, answer.stored)
    }
}
