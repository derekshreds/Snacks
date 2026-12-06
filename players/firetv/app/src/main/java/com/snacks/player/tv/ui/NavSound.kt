package com.snacks.player.tv.ui

import android.media.AudioManager
import android.os.Handler
import android.os.HandlerThread
import android.os.SystemClock
import android.view.KeyEvent
import android.view.View

/**
 * The soft tick a remote's move of the cursor makes: the TV's own navigation sound, as its home screen plays it (Fire OS
 * plays it only while its Navigation sounds setting is on). The window never plays it here, since Compose moves focus
 * itself; so a direction key arms it ([key]: the activity's keys and a menu window's, before anything acts on them), and
 * the first element to take focus after that plays it ([focusGained]: the app's focus nodes, PressGuardNode and
 * KeptFocusNode). One tick a press, in the press's direction. None when focus stays (an edge), when it moves by itself (a
 * screen's first focus, Back's return, after Select), inside the video player ([playerShown]) or in test runs (muted).
 * Played on a thread of its own (the sound service's call and the setting's read stay off a row move's frame).
 */
object NavSound {
    /** A focus taken this long after its key (ms) is still that key's move (focus callbacks run after the key, a frame on). */
    const val ARMED_MS = 250L

    private var armedAt = -1L
    private var effect = AudioManager.FX_FOCUS_NAVIGATION_DOWN
    private var audio: AudioManager? = null
    private val sounds: Handler by lazy { Handler(HandlerThread("NavSound").apply { start() }.looper) }
    private var players = 0

    /** Settings › Interface › Navigation sounds (the app keeps it current). */
    @Volatile var enabled = true

    /** Cursor moves that ticked so far, one each (checks read it; a muted test run counts them, unheard). */
    var ticks = 0
        private set

    /** A key in [view]'s window: a direction's press arms the tick; any other press (Select, Back) disarms it. */
    fun key(view: View, event: KeyEvent, nowMs: Long = SystemClock.uptimeMillis()) {
        if (event.action != KeyEvent.ACTION_DOWN) return
        val sound = effectFor(event.keyCode)
        if (sound == null) {
            armedAt = -1
            return
        }
        effect = sound
        armedAt = nowMs
        if (audio == null) audio = view.context.applicationContext.getSystemService(AudioManager::class.java)
    }

    /** An element took focus. */
    fun focusGained(nowMs: Long = SystemClock.uptimeMillis()) {
        if (!takes(armedAt, nowMs)) return
        armedAt = -1
        if (players > 0 || !enabled) return
        ticks++
        if (com.snacks.player.tv.playback.PlaybackFlags.muted) return
        val manager = audio ?: return
        val sound = effect
        // The TV's navigation sound, only while its Navigation sounds setting is on (the call reads it).
        sounds.post { runCatching { manager.playSoundEffect(sound) } }
    }

    /** The video player came on screen ([shown]) or left it: nothing ticks over a film. */
    fun playerShown(shown: Boolean) {
        players = (players + if (shown) 1 else -1).coerceAtLeast(0)
    }

    /** The TV's sound for a direction key; null for any other key. */
    fun effectFor(keyCode: Int): Int? = when (keyCode) {
        KeyEvent.KEYCODE_DPAD_UP -> AudioManager.FX_FOCUS_NAVIGATION_UP
        KeyEvent.KEYCODE_DPAD_DOWN -> AudioManager.FX_FOCUS_NAVIGATION_DOWN
        KeyEvent.KEYCODE_DPAD_LEFT -> AudioManager.FX_FOCUS_NAVIGATION_LEFT
        KeyEvent.KEYCODE_DPAD_RIGHT -> AudioManager.FX_FOCUS_NAVIGATION_RIGHT
        else -> null
    }

    /** Whether a focus taken at [nowMs] is the move of the key armed at [armedAt]. */
    fun takes(armedAt: Long, nowMs: Long): Boolean = armedAt >= 0 && nowMs - armedAt in 0..ARMED_MS
}
