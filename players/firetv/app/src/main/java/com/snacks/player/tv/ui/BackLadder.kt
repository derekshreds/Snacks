package com.snacks.player.tv.ui

import androidx.activity.compose.BackHandler
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import androidx.compose.animation.scaleOut
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.focusGroup
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusProperties
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp
import androidx.tv.material3.MaterialTheme
import androidx.tv.material3.Text

/**
 * Back on a top-level page (Home, Movies, TV Shows, Music, My List, Search, Settings). Title, person and album pages keep
 * Back = the page before. Pure: unit-tested.
 *  - Focus anywhere below the top: up to the top first (the page back at its start, focus on its tab in the top bar).
 *  - Already at the top of a page other than Home: Home.
 *  - Already at the top of Home: ask before leaving the app.
 */
object BackLadder {
    enum class Step { ToTop, Home, AskExit }

    fun step(onHome: Boolean, atTop: Boolean): Step = when {
        !atTop -> Step.ToTop
        onHome -> Step.AskExit
        else -> Step.Home
    }
}

/**
 * A top-level page's Back: [atTop] says whether focus is in the top bar; each step's action is the page's own. Back to the
 * top wins over focus still coming back to an element (Back again at once after Back from a page it opened, before focus is
 * back on it): every such ask on the screen ends first, and nothing comes back to that element afterwards.
 */
@Composable
fun PageBack(enabled: Boolean, onHome: Boolean, atTop: () -> Boolean, toTop: () -> Unit, home: () -> Unit, askExit: () -> Unit) {
    val kept = LocalKeptFocus.current
    val opener = LocalOpener.current
    BackHandler(enabled = enabled) {
        // Focus still on its way to an element of the page (Back at once as the page came back): not at the top, wherever
        // focus is meanwhile.
        when (BackLadder.step(onHome, atTop() && kept?.asking != true)) {
            BackLadder.Step.ToTop -> {
                kept?.endAsks()
                opener?.done()
                toTop()
            }
            BackLadder.Step.Home -> home()
            BackLadder.Step.AskExit -> askExit()
        }
    }
}

/**
 * A start screen with nowhere for Back to go back to (the profile picker with no Cancel, the Connect screen): Back asks
 * "Exit Snacks?" with Home's own dialog. Registered before the screen's own Back handlers, so any of those (a PIN pad's,
 * the picker's Cancel) comes first.
 */
@Composable
fun BackAsksExit(content: @Composable () -> Unit) {
    var asked by androidx.compose.runtime.saveable.rememberSaveable { androidx.compose.runtime.mutableStateOf(false) }
    val activity = androidx.compose.ui.platform.LocalContext.current as? android.app.Activity
    BackHandler(enabled = !asked) { asked = true }
    Box(Modifier.fillMaxSize()) {
        content()
        ExitDialog(asked, onExit = { activity?.finish() }, onCancel = { asked = false })
    }
}

/**
 * "Exit Snacks?" over the dimmed page: a rounded panel in the app's own style, Cancel first and current (an accidental
 * Back never leaves), Exit beside it. It fades and settles in, and out the same way; Back is Cancel; focus stays in it.
 */
@Composable
fun ExitDialog(visible: Boolean, onExit: () -> Unit, onCancel: () -> Unit) =
    ConfirmDialog(visible, "Exit Snacks?", body = null, confirm = "Exit", onConfirm = onExit, onCancel = onCancel, tag = "exit")

/**
 * A question before something that leaves the app ("Exit Snacks?", the Trailer's "Watch the trailer on YouTube?"), as
 * [ExitDialog] draws it: the panel over the dimmed page, its [title], an optional one-line [body], Cancel first and current,
 * [confirm] beside it. Back is Cancel; focus stays in it. Its parts are tagged [tag]-dialog, -cancel and -confirm.
 */
@Composable
fun ConfirmDialog(visible: Boolean, title: String, body: String?, confirm: String, onConfirm: () -> Unit, onCancel: () -> Unit, tag: String) {
    AnimatedVisibility(
        visible = visible,
        enter = fadeIn(tween(200, easing = Settle)),
        exit = fadeOut(tween(180, easing = Settle)),
    ) {
        BackHandler(onBack = onCancel)
        Box(Modifier.fillMaxSize().background(Color(0xB3040507)), contentAlignment = Alignment.Center) {
            val shape = RoundedCornerShape(16.dp)
            Column(
                Modifier
                    .animateEnterExit(enter = scaleIn(tween(200, easing = Settle), initialScale = 0.96f), exit = scaleOut(tween(180, easing = Settle), targetScale = 0.96f))
                    .widthIn(min = 300.dp)
                    .shadow(24.dp, shape)
                    .background(Palette.Surface3, shape)
                    .border(0.5.dp, Palette.Hairline, shape)
                    .padding(horizontal = 28.dp, vertical = 24.dp)
                    .testTag("$tag-dialog"),
                horizontalAlignment = Alignment.CenterHorizontally,
            ) {
                Text(title, style = MaterialTheme.typography.headlineSmall, color = Palette.Text)
                if (body != null) {
                    Spacer(Modifier.height(8.dp))
                    Text(body, style = Type.Info, color = Palette.Text2)
                }
                Spacer(Modifier.height(20.dp))
                @OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
                Row(
                    // Focus never leaves the dialog for the page behind it by the D-pad (Cancel itself puts focus back where Back
                    // asked from: a request this rule must let through).
                    Modifier.focusProperties {
                        exit = { direction ->
                            if (direction == androidx.compose.ui.focus.FocusDirection.Up || direction == androidx.compose.ui.focus.FocusDirection.Down ||
                                direction == androidx.compose.ui.focus.FocusDirection.Left || direction == androidx.compose.ui.focus.FocusDirection.Right
                            ) FocusRequester.Cancel else FocusRequester.Default
                        }
                    }.focusGroup(),
                    horizontalArrangement = Arrangement.spacedBy(12.dp),
                ) {
                    PillButton("Cancel", onClick = onCancel, primary = true, label = "dialog Cancel", modifier = Modifier.initialFocus(true).testTag("$tag-cancel"))
                    PillButton(confirm, onClick = onConfirm, label = "dialog $confirm", modifier = Modifier.testTag("$tag-confirm"))
                }
            }
        }
    }
}
