package com.snacks.player.tv.ui

import android.content.Context
import com.snacks.player.tv.BuildConfig
import androidx.compose.ui.composed
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.platform.testTag
import java.io.File

/**
 * Debug builds only: the label of the focused button, kept in the app's private files (`files/focus.txt`) so the on-TV
 * checks can confirm what a Select would press before pressing it (they never press Trailer). Cleared when it loses focus.
 */
object DebugFocus {
    private var current = ""

    /** Tests only: when set, each focusable's debugFocus composed again is counted here by its label. */
    @Volatile var composedBy: HashMap<String, Int>? = null

    /** [label] gained ([focused]) or lost focus. A loss clears the file only if that label is still the one in it, so a
     *  late blur from the previous button never wipes the new one's label. */
    fun mark(context: Context, label: String, focused: Boolean) {
        if (!BuildConfig.DEBUG) return
        synchronized(this) {
            if (focused) current = label else if (current == label) current = "" else return
            com.snacks.player.tv.FrameLog.focus(current)
            runCatching { File(context.filesDir, "focus.txt").writeText(current) }
        }
    }
}

/**
 * [debugFocus] with its label built only in debug builds: a card's label (its row, place and title) is never put
 * together in release or timing builds, where the modifier does nothing.
 */
fun androidx.compose.ui.Modifier.debugFocus(label: () -> String): androidx.compose.ui.Modifier =
    if (!BuildConfig.DEBUG) this else debugFocus(label())

/** A test tag built only in debug builds (the tests' tags on cards that are composed often): nothing in other builds. */
fun androidx.compose.ui.Modifier.debugTag(tag: () -> String): androidx.compose.ui.Modifier =
    if (!BuildConfig.DEBUG) this else this.testTag(tag())

/** [DebugFocus.mark] for a focusable that has no label of its own (cards, avatars, menu rows). A no-op in release builds. */
fun androidx.compose.ui.Modifier.debugFocus(label: String): androidx.compose.ui.Modifier =
    if (!BuildConfig.DEBUG) this else composed {
        DebugFocus.composedBy?.merge(label, 1, Int::plus)
        val context = androidx.compose.ui.platform.LocalContext.current
        val was = androidx.compose.runtime.remember { booleanArrayOf(false) }
        androidx.compose.ui.Modifier.onFocusChanged {
            if (it.isFocused != was[0]) {
                was[0] = it.isFocused
                DebugFocus.mark(context, label, it.isFocused)
            }
        }
    }
