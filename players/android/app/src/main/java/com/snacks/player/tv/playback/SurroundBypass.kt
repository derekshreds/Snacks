package com.snacks.player.tv.playback

import android.content.Context
import android.media.audiofx.AudioEffect
import android.os.Handler
import android.os.Looper
import android.util.Log
import java.util.UUID

/**
 * Music only: the TV's own virtual surround (DTS Virtual:X on MediaTek Fire TV Edition TVs) runs on everything the TV
 * plays and spreads stereo music thin. While music plays this takes control of that output-mix effect and switches it
 * off; once the music has stopped sounding it puts the effect back as it was and hands control back to the TV (switched
 * back at the pause itself, the last ~30 ms still leaving the speakers burst out wide and loud). The TV's other sound
 * settings (tone, balance, EQ) and films are untouched. A launch after the app died mid-song restores what it switched
 * off (a stored flag). Main thread only.
 */
class SurroundBypass(
    private val mix: OutputMix,
    private val marker: Marker,
    private val later: Scheduler,
) {

    /** An effect the device offers (AudioEffect.queryEffects). */
    data class Effect(val type: UUID, val uuid: UUID, val name: String)

    /** A handle on an output-mix effect, ours at the highest priority. */
    interface Handle {
        val hasControl: Boolean
        val enabled: Boolean
        fun setEnabled(on: Boolean)
        fun release()
    }

    /** The output mix's effects (the platform, or a test's fake). */
    interface OutputMix {
        fun effects(): List<Effect>
        fun open(effect: Effect): Handle?
    }

    /** Whether an effect was switched off and not yet put back (survives the process). */
    interface Marker {
        var pending: Boolean
    }

    /** Runs a block after a delay; the returned function cancels it. */
    fun interface Scheduler {
        fun after(delayMs: Long, block: () -> Unit): () -> Unit
    }

    private val held = mutableListOf<Pair<Handle, Boolean>>()
    private var restoring: (() -> Unit)? = null

    /** Whether the bypass is on now (tests). */
    val engaged: Boolean get() = held.isNotEmpty()

    /**
     * Music sounding (or about to) or not: on → the virtual surround off at once (before the first sample); off → put
     * back [RESTORE_DELAY_MS] later, once the output has drained; playing again before then keeps it off.
     */
    fun follow(playing: Boolean) {
        if (playing) {
            restoring?.invoke()
            restoring = null
            engage()
        } else if (held.isNotEmpty() && restoring == null) {
            restoring = later.after(RESTORE_DELAY_MS) {
                restoring = null
                disengage()
            }
        }
    }

    /** Music started playing: the virtual surround off. */
    fun engage() {
        if (held.isNotEmpty()) return
        for (effect in mix.effects().filter { isVirtualSurround(it.name) }) {
            val handle = mix.open(effect) ?: continue
            if (!handle.hasControl) {
                handle.release()
                continue
            }
            val was = handle.enabled
            if (was) {
                marker.pending = true
                handle.setEnabled(false)
            }
            held += handle to was
        }
    }

    /** The effect back as it was, control back to the TV, now. */
    fun disengage() {
        restoring?.invoke()
        restoring = null
        if (held.isEmpty()) return
        for ((handle, was) in held) {
            if (was) runCatching { handle.setEnabled(true) }
            runCatching { handle.release() }
        }
        held.clear()
        marker.pending = false
    }

    /** At launch: an effect a previous run switched off and never put back is switched on again. */
    fun recover() {
        if (!marker.pending) return
        for (effect in mix.effects().filter { isVirtualSurround(it.name) }) {
            val handle = mix.open(effect) ?: continue
            if (handle.hasControl && !handle.enabled) runCatching { handle.setEnabled(true) }
            handle.release()
        }
        marker.pending = false
    }

    companion object {
        private const val TAG = "SurroundBypass"
        private val VIRTUAL_X = Regex("""virtual\s*:?\s*x\b""", RegexOption.IGNORE_CASE)

        /** How long after music stops the effect is put back: the mixer's and the TV's buffers have played out. */
        const val RESTORE_DELAY_MS = 600L

        /** The TV's virtual surround, by the effect's name ("DTS Virtual:x"). */
        fun isVirtualSurround(name: String): Boolean = VIRTUAL_X.containsMatchIn(name)

        /** The platform's output mix, a flag in the app's preferences, the main looper. */
        fun forDevice(context: Context): SurroundBypass {
            val prefs = context.getSharedPreferences("snacks.audio", Context.MODE_PRIVATE)
            val main = Handler(Looper.getMainLooper())
            return SurroundBypass(
                PlatformOutputMix,
                object : Marker {
                    override var pending: Boolean
                        get() = prefs.getBoolean("surroundBypassed", false)
                        set(value) { prefs.edit().putBoolean("surroundBypassed", value).apply() }
                },
                { delayMs, block ->
                    val task = Runnable { block() }
                    main.postDelayed(task, delayMs)
                    ({ main.removeCallbacks(task) })
                },
            )
        }

        /**
         * AudioEffect on session 0 (the output mix) at the highest priority: the platform's constructor for an effect by
         * UUID is not in the SDK, so it is reached by reflection; a device that refuses it (or has no such effect) keeps
         * its sound as it is.
         */
        private object PlatformOutputMix : OutputMix {
            private const val OUTPUT_MIX = 0

            override fun effects(): List<Effect> = runCatching {
                AudioEffect.queryEffects().orEmpty().map { Effect(it.type, it.uuid, it.name.orEmpty()) }
            }.getOrElse {
                Log.w(TAG, "no effect list: $it")
                emptyList()
            }

            override fun open(effect: Effect): Handle? = runCatching {
                val constructor = AudioEffect::class.java.getConstructor(
                    UUID::class.java, UUID::class.java, Int::class.javaPrimitiveType, Int::class.javaPrimitiveType,
                )
                val audio = constructor.newInstance(effect.type, effect.uuid, Int.MAX_VALUE, OUTPUT_MIX) as AudioEffect
                Log.i(TAG, "${effect.name}: control=${audio.hasControl()} enabled=${audio.enabled}")
                object : Handle {
                    override val hasControl: Boolean get() = audio.hasControl()
                    override val enabled: Boolean get() = audio.enabled
                    override fun setEnabled(on: Boolean) {
                        val status = audio.setEnabled(on)
                        Log.i(TAG, "${effect.name}: enabled=$on status=$status")
                    }
                    override fun release() = audio.release()
                }
            }.getOrElse {
                Log.w(TAG, "${effect.name}: not opened: ${it.cause ?: it}")
                null
            }
        }
    }
}
