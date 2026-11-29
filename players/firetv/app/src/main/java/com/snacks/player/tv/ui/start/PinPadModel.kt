package com.snacks.player.tv.ui.start

import kotlin.math.ceil

/**
 * PIN pad state (the desktop's components/pin-pad-model.js). The server never says how long a PIN is (4–8 digits), so
 * submitting is explicit. A lockout (`retryAfterSeconds` on pin_invalid / pin_required / too_many_attempts) counts down.
 * Pure: unit-tested.
 */
data class PinPadModel(
    val digits: String = "",
    val message: String = "",
    val busy: Boolean = false,
    val lockedUntilMs: Long = 0L,
) {
    fun locked(nowMs: Long): Boolean = nowMs < lockedUntilMs

    fun lockSeconds(nowMs: Long): Int = if (locked(nowMs)) ceil((lockedUntilMs - nowMs) / 1000.0).toInt() else 0

    fun press(digit: Char, nowMs: Long): PinPadModel {
        if (digit !in '0'..'9' || busy || locked(nowMs) || digits.length >= MAX) return this
        return copy(digits = digits + digit, message = "")
    }

    fun erase(): PinPadModel = if (busy || digits.isEmpty()) this else copy(digits = digits.dropLast(1))

    fun canSubmit(nowMs: Long): Boolean = !busy && !locked(nowMs) && digits.length >= MIN

    fun submitted(): PinPadModel = copy(busy = true)

    /** A failed submit: a lockout counts down, a wrong PIN says so, anything else shows the server's sentence. */
    fun failed(code: String?, serverMessage: String?, retryAfterSeconds: Int?, nowMs: Long): PinPadModel {
        val cleared = copy(digits = "", busy = false)
        if (retryAfterSeconds != null && retryAfterSeconds > 0) {
            return cleared.copy(lockedUntilMs = nowMs + retryAfterSeconds * 1000L, message = LOCKED)
        }
        if (code == "pin_invalid" || code == "pin_required") return cleared.copy(message = WRONG)
        return cleared.copy(message = serverMessage?.takeIf { it.isNotBlank() } ?: FAILED)
    }

    /** The clock moved: an ended lockout clears its message. */
    fun tick(nowMs: Long): PinPadModel =
        if (lockedUntilMs != 0L && !locked(nowMs)) copy(lockedUntilMs = 0L, message = if (message == LOCKED) "" else message) else this

    companion object {
        const val MIN = 4
        const val MAX = 8
        const val WRONG = "That PIN didn't match. Try again."
        const val LOCKED = "Too many tries."
        const val FAILED = "Couldn't unlock this profile."
    }
}
