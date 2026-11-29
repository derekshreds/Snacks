package com.snacks.player.tv.api

import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import java.util.Calendar
import java.util.TimeZone

/** Turning what the user typed into the server's base URL, and reading the server's timestamps. Pure: unit-tested. */
object ServerAddress {

    /** The Snacks default port (the control panel and the player API share it). */
    const val DEFAULT_PORT = 6767

    private val HOST = Regex("^(\\[[0-9A-Fa-f:.]+]|[A-Za-z0-9]([A-Za-z0-9-]{0,62}[A-Za-z0-9])?(\\.[A-Za-z0-9]([A-Za-z0-9-]{0,62}[A-Za-z0-9])?)*)$")

    /**
     * `192.168.1.5:6767`, `http://nas.local:6767/`, `https://snacks.example.com` → `scheme://host[:port]/`, or null when
     * it is not an address. No scheme means http (a LAN server); no port with no scheme means the Snacks port 6767.
     * A path, query or credentials are refused rather than guessed at.
     */
    fun normalize(input: String): String? {
        var text = input.trim()
        if (text.isEmpty() || text.length > 255 || text.any { it.isWhitespace() }) return null
        var scheme = "http"
        val schemeEnd = text.indexOf("://")
        val hadScheme = schemeEnd >= 0
        if (hadScheme) {
            scheme = text.substring(0, schemeEnd).lowercase()
            if (scheme != "http" && scheme != "https") return null
            text = text.substring(schemeEnd + 3)
        }
        text = text.trimEnd('/')
        if (text.isEmpty() || text.contains('/') || text.contains('?') || text.contains('#') || text.contains('@')) return null

        val host: String
        var port: Int? = null
        if (text.startsWith("[")) {
            val close = text.indexOf(']')
            if (close < 0) return null
            host = text.substring(0, close + 1)
            val rest = text.substring(close + 1)
            if (rest.isNotEmpty()) {
                if (!rest.startsWith(":")) return null
                port = rest.substring(1).toIntOrNull() ?: return null
            }
        } else {
            val colon = text.lastIndexOf(':')
            if (colon >= 0) {
                host = text.substring(0, colon)
                port = text.substring(colon + 1).toIntOrNull() ?: return null
            } else {
                host = text
            }
        }
        if (!HOST.matches(host)) return null
        if (port != null && (port < 1 || port > 65535)) return null
        if (port == null && !hadScheme) port = DEFAULT_PORT
        val defaultPort = if (scheme == "https") 443 else 80
        val portPart = if (port == null || port == defaultPort) "" else ":$port"
        val address = "$scheme://${host.lowercase()}$portPart/"
        // Only an address the HTTP client takes too (it refuses some bracketed hosts the pattern lets through: `[1]`).
        return address.takeIf { it.toHttpUrlOrNull() != null }
    }

    /** A server-relative path (`/api/media/v1/…`) against the base URL (`http://host:port/`). Absolute URLs pass through. */
    fun resolve(base: String, path: String): String = when {
        path.startsWith("http://") || path.startsWith("https://") -> path
        path.startsWith("/") -> base.trimEnd('/') + path
        else -> base.trimEnd('/') + "/" + path
    }

    private val ISO = Regex("^(\\d{4})-(\\d{2})-(\\d{2})T(\\d{2}):(\\d{2}):(\\d{2})(\\.(\\d{1,9}))?(Z|([+-])(\\d{2}):?(\\d{2}))?$")

    /** `2026-11-20T19:15:00.123Z` (the server's wire format; offsets accepted too) → epoch milliseconds, or null. */
    fun parseInstantMillis(text: String?): Long? {
        val match = ISO.matchEntire(text?.trim() ?: return null) ?: return null
        val g = match.groupValues
        val calendar = Calendar.getInstance(TimeZone.getTimeZone("UTC"))
        calendar.clear()
        calendar.set(g[1].toInt(), g[2].toInt() - 1, g[3].toInt(), g[4].toInt(), g[5].toInt(), g[6].toInt())
        val fraction = g[8]
        val millis = if (fraction.isEmpty()) 0 else (fraction + "00").substring(0, 3).toInt()
        var epoch = calendar.timeInMillis + millis
        if (g[10].isNotEmpty()) {
            val offset = (g[11].toInt() * 60 + g[12].toInt()) * 60_000L
            epoch -= if (g[10] == "+") offset else -offset
        }
        return epoch
    }
}
