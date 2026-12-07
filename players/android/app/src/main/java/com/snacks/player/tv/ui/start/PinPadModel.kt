package com.snacks.player.tv.ui.start

import kotlin.math.ceil

/**
 * PIN pad state (the desktop's components/pin-pad-model.js). When the server says how long the PIN is ([length], 4–8),
 * the pad takes that many digits and submits as the last one goes in ([complete]); without it (a PIN set before the server
 * kept its length) submitting is explicit. A lockout (`retryAfterSeconds` on pin_invalid / pin_required /
 * too_many_attempts) counts down. Pure: unit-tested.
 */
data class PinPadModel(
    val digits: String = "",
    val message: String = "",
    val busy: Boolean = false,
    val lockedUntilMs: Long = 0L,
    val length: Int? = null,
    /** Misses in a row (a wrong PIN). */
    val misses: Int = 0,
) {
    /** The PIN's length when it can be trusted (4–8), else null. */
    val knownLength: Int? get() = length?.takeIf { it in MIN..MAX }

    /** Every digit of a PIN of known length is in: the pad submits by itself. */
    val complete: Boolean get() = knownLength?.let { digits.length == it } ?: false

    fun locked(nowMs: Long): Boolean = nowMs < lockedUntilMs

    fun lockSeconds(nowMs: Long): Int = if (locked(nowMs)) ceil((lockedUntilMs - nowMs) / 1000.0).toInt() else 0

    fun press(digit: Char, nowMs: Long): PinPadModel {
        if (digit !in '0'..'9' || busy || locked(nowMs) || digits.length >= (knownLength ?: MAX)) return this
        return copy(digits = digits + digit, message = "")
    }

    fun erase(): PinPadModel = if (busy || digits.isEmpty()) this else copy(digits = digits.dropLast(1))

    fun canSubmit(nowMs: Long): Boolean =
        !busy && !locked(nowMs) && knownLength.let { if (it != null) digits.length == it else digits.length >= MIN }

    fun submitted(): PinPadModel = copy(busy = true)

    /** A failed submit: a lockout counts down, a wrong PIN says so, anything else shows the server's sentence. */
    fun failed(code: String?, serverMessage: String?, retryAfterSeconds: Int?, nowMs: Long): PinPadModel {
        // Two misses in a row at a known length: the PIN may have been changed to another length since this device learnt
        // it, so the pad takes any 4–8 digits and → again (one typo keeps it unlocking at the last digit).
        val miss = code == "pin_invalid" || code == "pin_required"
        val count = if (miss) misses + 1 else misses
        val cleared = copy(digits = "", busy = false, misses = count, length = if (length != null && count >= 2) null else length)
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
