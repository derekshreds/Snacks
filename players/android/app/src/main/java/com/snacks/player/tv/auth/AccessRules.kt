package com.snacks.player.tv.auth

/** When an access token is renewed (pure; unit-tested). Mirrors the desktop player's 60 s skew (electron/auth.cjs). */
object AccessRules {

    /** An access token is renewed this long before it expires. */
    const val REFRESH_SKEW_MS = 60_000L

    /** Due for renewal: unknown expiry never is; otherwise within [REFRESH_SKEW_MS] of the end (or past it). */
    fun needsRefresh(expiresAtMs: Long?, nowMs: Long): Boolean =
        expiresAtMs != null && expiresAtMs - nowMs <= REFRESH_SKEW_MS

    fun expired(expiresAtMs: Long?, nowMs: Long): Boolean = expiresAtMs != null && expiresAtMs <= nowMs

    /** The PIN the server accepts: 4 to 8 digits (PlayerCredentials.PinPattern). */
    fun isValidPin(pin: String): Boolean = pin.length in 4..8 && pin.all { it in '0'..'9' }

    /** Free-text device fields are bounded by the server (device name 128, platform 32). */
    fun clip(text: String, max: Int): String = text.trim().filter { it >= ' ' }.take(max)
}
