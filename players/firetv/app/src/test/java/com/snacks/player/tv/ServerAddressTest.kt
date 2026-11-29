package com.snacks.player.tv

import com.snacks.player.tv.api.ServerAddress
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class ServerAddressTest {

    @Test
    fun hostAndPortBecomeAnHttpBaseUrl() {
        assertEquals("http://192.168.1.135:7580/", ServerAddress.normalize("192.168.1.135:7580"))
        assertEquals("http://192.168.1.135:7580/", ServerAddress.normalize("  http://192.168.1.135:7580/ "))
    }

    @Test
    fun aBareHostGetsTheSnacksPort() {
        assertEquals("http://nas.local:6767/", ServerAddress.normalize("NAS.local"))
    }

    @Test
    fun httpsKeepsItsSchemeAndDropsTheDefaultPort() {
        assertEquals("https://snacks.example.com/", ServerAddress.normalize("https://snacks.example.com"))
        assertEquals("https://snacks.example.com/", ServerAddress.normalize("https://snacks.example.com:443"))
        assertEquals("https://snacks.example.com:8443/", ServerAddress.normalize("https://snacks.example.com:8443"))
    }

    @Test
    fun ipv6LiteralsAreAccepted() {
        assertEquals("http://[fd00::12]:6767/", ServerAddress.normalize("[fd00::12]:6767"))
    }

    @Test
    fun pathsCredentialsAndGarbageAreRefused() {
        assertNull(ServerAddress.normalize(""))
        assertNull(ServerAddress.normalize("ftp://host"))
        assertNull(ServerAddress.normalize("host:99999"))
        assertNull(ServerAddress.normalize("host:abc"))
        assertNull(ServerAddress.normalize("http://host/snacks"))
        assertNull(ServerAddress.normalize("user@host:6767"))
        assertNull(ServerAddress.normalize("two words"))
    }

    @Test
    fun serverRelativePathsResolveAgainstTheBase() {
        assertEquals(
            "http://10.0.0.2:6767/api/media/v1/playback/sessions/ps_abc/master.m3u8",
            ServerAddress.resolve("http://10.0.0.2:6767/", "/api/media/v1/playback/sessions/ps_abc/master.m3u8"),
        )
        assertEquals("https://cdn.example/x.vtt", ServerAddress.resolve("http://10.0.0.2:6767/", "https://cdn.example/x.vtt"))
    }

    @Test
    fun theServersTimestampsParseToEpochMillis() {
        assertEquals(1_763_666_100_123L, ServerAddress.parseInstantMillis("2025-11-20T19:15:00.123Z"))
        assertEquals(1_763_666_100_000L, ServerAddress.parseInstantMillis("2025-11-20T19:15:00Z"))
        assertEquals(1_763_666_100_000L, ServerAddress.parseInstantMillis("2025-11-20T20:15:00+01:00"))
        assertNull(ServerAddress.parseInstantMillis("yesterday"))
        assertNull(ServerAddress.parseInstantMillis(null))
    }
}
