package com.snacks.player.tv

import android.app.Activity
import android.view.KeyEvent
import android.view.ViewGroup

/**
 * Timing builds' `edgekeys`: a direction's press that nothing in the app took is taken by the activity while the window's
 * focused View is the Compose view. Compose takes a press that moves focus (or that a row's end cancels); one with no
 * card that way (a row's end or start, the rail's foot) it leaves, and the window then searches every View for one to
 * focus (FocusFinder: each View group's children sorted by place, on Android 9 a View for each of Compose's layers).
 * Every focusable is inside Compose, so that search finds nothing; taken here, it is not made. With no View focused
 * (the window not yet given to Compose), the press goes on as before, and the window gives Compose focus.
 */
internal object EdgeKeys {
    private val DIRECTIONS = intArrayOf(KeyEvent.KEYCODE_DPAD_UP, KeyEvent.KEYCODE_DPAD_DOWN, KeyEvent.KEYCODE_DPAD_LEFT, KeyEvent.KEYCODE_DPAD_RIGHT)

    /** Whether [event], which nothing in [activity] took, is taken there now. */
    fun taken(activity: Activity, event: KeyEvent): Boolean {
        if (!PerfSwitches.edgeKeys || event.action != KeyEvent.ACTION_DOWN || event.keyCode !in DIRECTIONS) return false
        val focused = activity.window.decorView.findFocus() ?: return false
        return focused === composeView(activity)
    }

    /** The Compose view of [activity]'s content (the view Compose's content is set in holds it). */
    private fun composeView(activity: Activity): android.view.View? =
        (activity.findViewById<ViewGroup>(android.R.id.content)?.getChildAt(0) as? ViewGroup)?.getChildAt(0)
}
