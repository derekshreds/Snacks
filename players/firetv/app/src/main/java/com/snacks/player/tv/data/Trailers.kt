package com.snacks.player.tv.data

import com.snacks.player.tv.api.Trailer

/**
 * The Trailer button: the desktop's choice of trailer (detail-model.js trailerKey, security.cjs trailerUrl) opened in the
 * YouTube app by a deep link. No WebView, no stream extraction, never a chooser or a browser: the first YouTube app that
 * resolves the link gets it, and with none the button is not shown. Pure: unit-tested.
 */
object Trailers {
    private val KEY = Regex("^[A-Za-z0-9_-]{11}$")

    /** YouTube on Fire TV, then Google TV / Android TV, then the phone app, in that order. */
    val PACKAGES = listOf("com.amazon.firetv.youtube", "com.google.android.youtube.tv", "com.google.android.youtube")

    /** The first YouTube trailer with a valid video id, or null. */
    fun youtubeKey(trailers: List<Trailer>): String? =
        trailers.firstOrNull { it.site.equals("youtube", ignoreCase = true) && KEY.matches(it.key) }?.key

    /** `https://www.youtube.com/watch?v=<key>` (the desktop's trailerUrl); null for an invalid id. */
    fun watchUrl(key: String): String? = if (KEY.matches(key)) "https://www.youtube.com/watch?v=$key" else null

    /** The first package of [PACKAGES] that [resolves] the watch link, or null (then there is no Trailer button). */
    fun pickPackage(resolves: (String) -> Boolean): String? = PACKAGES.firstOrNull(resolves)
}
