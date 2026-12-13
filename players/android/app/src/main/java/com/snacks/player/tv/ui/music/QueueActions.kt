package com.snacks.player.tv.ui.music

import android.view.KeyEvent
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.tv.material3.MaterialTheme
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.playback.MusicController
import com.snacks.player.tv.ui.CutText
import com.snacks.player.tv.ui.MenuEntry
import com.snacks.player.tv.ui.MenuPopover
import com.snacks.player.tv.ui.Palette
import com.snacks.player.tv.ui.PillButton
import com.snacks.player.tv.ui.SnacksIcon
import com.snacks.player.tv.ui.focusHandle
import com.snacks.player.tv.ui.requestFocusIfAttached
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.collectLatest

/** Music cards share one controller across Home, the library, search and detail screens. */
internal val LocalMusic = staticCompositionLocalOf<MusicController?> { null }

internal class QueueAnchor {
    private val requester = FocusRequester()
    private var open by mutableStateOf(false)
    var focused by mutableStateOf(false)
        private set

    fun show() { open = true }

    val modifier = Modifier.focusHandle(requester).onFocusChanged { focused = it.isFocused }
        .onPreviewKeyEvent {
            val key = it.nativeKeyEvent
            if (key.keyCode != KeyEvent.KEYCODE_MENU) {
                false
            } else {
                if (key.action == KeyEvent.ACTION_DOWN && key.repeatCount == 0) show()
                true
            }
        }

    @Composable
    fun Popup(music: MusicController, item: Item, source: Item? = null) {
        if (!open) return
        MenuPopover(
            label = if (item.type == "artist") "Top songs" else item.title,
            entries = listOf(
                MenuEntry("Play next", icon = "next") { music.queueItem(item, next = true, source = source) },
                MenuEntry("Add to queue", icon = "queue") { music.queueItem(item, next = false, source = source) },
            ),
            onDismiss = {
                open = false
                requester.requestFocusIfAttached()
            },
            alignEnd = source != null,
            onScreen = true,
        )
    }
}

@Composable
internal fun QueueButton(music: MusicController, item: Item) {
    val menu = remember(item.id) { QueueAnchor() }
    Box {
        PillButton("Queue", onClick = menu::show, large = true, icon = "queue", modifier = menu.modifier)
        menu.Popup(music, item)
    }
}

@Composable
internal fun QueueNotice(music: MusicController, modifier: Modifier) {
    var message by remember { mutableStateOf("") }
    var visible by remember { mutableStateOf(false) }
    LaunchedEffect(music) {
        music.notices.collectLatest {
            message = it
            visible = true
            delay(2400)
            visible = false
        }
    }
    AnimatedVisibility(visible, modifier.padding(bottom = 27.dp), enter = fadeIn(), exit = fadeOut()) {
        val shape = RoundedCornerShape(24.dp)
        Row(
            Modifier.widthIn(max = 520.dp).background(Palette.Surface3, shape).border(0.5.dp, Palette.Hairline, shape)
                .padding(horizontal = 16.dp, vertical = 10.dp).semantics { liveRegion = LiveRegionMode.Polite },
            verticalAlignment = Alignment.CenterVertically,
        ) {
            SnacksIcon("queue", Palette.Accent, 16.dp)
            Spacer(Modifier.width(9.dp))
            CutText(message, style = MaterialTheme.typography.bodyMedium, color = Palette.Text, maxLines = 1)
        }
    }
}
