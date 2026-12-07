package com.snacks.player.tv.ui.start

import com.snacks.player.tv.ui.pressGuard
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.graphics.toArgb
import com.snacks.player.tv.ui.debugFocus
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import com.snacks.player.tv.ui.CutText
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.key.Key
import androidx.compose.ui.input.key.KeyEventType
import androidx.compose.ui.input.key.key
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.input.key.type
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.focus.focusProperties
import androidx.compose.runtime.mutableStateOf
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.draw.drawBehind
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.border
import androidx.compose.ui.unit.sp
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import androidx.lifecycle.viewmodel.compose.viewModel
import androidx.tv.material3.MaterialTheme
import androidx.tv.material3.Text
import com.snacks.player.tv.AppGraph
import com.snacks.player.tv.R
import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.User
import com.snacks.player.tv.ui.Avatar
import com.snacks.player.tv.ui.ErrorText
import com.snacks.player.tv.ui.FocusSurface
import com.snacks.player.tv.ui.Palette
import com.snacks.player.tv.ui.PillButton
import com.snacks.player.tv.ui.Spinner
import com.snacks.player.tv.ui.TvTextField
import com.snacks.player.tv.ui.initialFocus
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import com.snacks.player.tv.ui.withText

/* ======================= Connect ======================= */

class ConnectViewModel(private val graph: AppGraph) : ViewModel() {
    data class State(val address: String = "", val busy: Boolean = false, val error: String? = null)

    private val _state = MutableStateFlow(State())
    val state: StateFlow<State> = _state.asStateFlow()

    fun edit(text: String) = _state.update { it.copy(address = text, error = null) }

    fun connect() {
        if (_state.value.busy) return
        _state.update { it.copy(busy = true, error = null) }
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            try {
                graph.auth.connect(_state.value.address)
            } catch (error: ApiException) {
                _state.update { it.copy(error = error.message) }
            } finally {
                _state.update { it.copy(busy = false) }
            }
        }
    }
}

@Composable
fun ConnectScreen(graph: AppGraph) {
    val vm = viewModel { ConnectViewModel(graph) }
    val state by vm.state.collectAsState()
    // connect.js:225-247: "Welcome to Snacks", its lead, the address field with the server icon, its hint, and a
    // full-width btn-lg Connect.
    StartFrame(title = "Welcome to Snacks", subtitle = "Your movies, shows and music — beautifully played. Connect to your Snacks server to begin.") {
        TvTextField(
            value = state.address,
            onValueChange = vm::edit,
            label = "Server address",
            keyboardType = KeyboardType.Uri,
            imeAction = ImeAction.Go,
            onSubmit = vm::connect,
            placeholder = "http://192.168.1.20:6767",
            leadingIcon = "server",
            modifier = Modifier.fillMaxWidth().initialFocus(true),
        )
        Spacer(Modifier.height(6.dp))
        Text("Find it in Snacks → Settings → Media Server.", style = MaterialTheme.typography.labelMedium, color = Palette.Text3)
        Spacer(Modifier.height(18.dp))
        Box(Modifier.fillMaxWidth()) {
            PillButton("Connect", onClick = vm::connect, primary = true, large = true, modifier = Modifier.fillMaxWidth())
            if (state.busy) Spinner(Modifier.align(Alignment.CenterEnd).padding(end = 12.dp), size = 20.dp)
        }
        ErrorText(state.error, Modifier.padding(top = 14.dp))
    }
}

/* ======================= Sign in ======================= */

class SignInViewModel(private val graph: AppGraph) : ViewModel() {
    // The password stays in this view model only: never in saved state, never logged.
    data class State(val username: String = "", val password: String = "", val busy: Boolean = false, val error: String? = null)

    private val _state = MutableStateFlow(State())
    val state: StateFlow<State> = _state.asStateFlow()

    fun username(text: String) = _state.update { it.copy(username = text, error = null) }
    fun password(text: String) = _state.update { it.copy(password = text, error = null) }

    fun signIn() {
        val current = _state.value
        if (current.busy) return
        _state.update { it.copy(busy = true, error = null) }
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            try {
                graph.auth.signIn(current.username, current.password)
                _state.update { it.copy(password = "") }
            } catch (error: ApiException) {
                _state.update { it.copy(error = signInMessage(error), password = "") }
            } finally {
                _state.update { it.copy(busy = false) }
            }
        }
    }

    private fun signInMessage(error: ApiException): String = when (error.code) {
        "unauthorized" -> "The username or password is incorrect."
        "device_limit" -> "This account has reached its device limit. Remove a device on the server and try again."
        "too_many_attempts" -> "Too many attempts. Wait ${error.retryAfterSeconds ?: 30} seconds and try again."
        else -> error.message
    }
}

@Composable
fun SignInScreen(graph: AppGraph) {
    val vm = viewModel { SignInViewModel(graph) }
    val state by vm.state.collectAsState()
    val auth by graph.auth.state.collectAsState()
    // From "Add profile", Back returns to the picker; otherwise it goes back to choosing a server.
    BackHandler { if (auth.addingAccount) graph.auth.cancelAddAccount() else graph.auth.forgetServer() }
    val subtitle = if (auth.addingAccount) {
        "Add another account's profiles. This TV keeps one account at a time: signing in replaces the profiles shown now."
    } else {
        null
    }
    // connect.js:287-311: "Sign in to <server>", the server line (its icon, the host), the fields, a full-width Sign in.
    val title = when {
        auth.addingAccount -> "Add profile"
        auth.serverName.isNotBlank() -> "Sign in to ${auth.serverName}"
        else -> "Sign in"
    }
    StartFrame(title = title, subtitle = subtitle, server = auth.serverUrl?.substringAfter("://")?.trimEnd('/')) {
        TvTextField(
            value = state.username,
            onValueChange = vm::username,
            label = "User name",
            modifier = Modifier.fillMaxWidth().initialFocus(true),
        )
        Spacer(Modifier.height(14.dp))
        TvTextField(
            value = state.password,
            onValueChange = vm::password,
            label = "Password",
            secret = true,
            imeAction = ImeAction.Done,
            onSubmit = vm::signIn,
            modifier = Modifier.fillMaxWidth(),
        )
        Spacer(Modifier.height(20.dp))
        Box(Modifier.fillMaxWidth()) {
            PillButton("Sign in", onClick = vm::signIn, primary = true, large = true, modifier = Modifier.fillMaxWidth())
            if (state.busy) Spinner(Modifier.align(Alignment.CenterEnd).padding(end = 12.dp), size = 20.dp)
        }
        Spacer(Modifier.height(10.dp))
        PillButton("Change server", onClick = { graph.auth.forgetServer() }, ghost = true, modifier = Modifier.align(Alignment.CenterHorizontally))
        ErrorText(state.error ?: auth.notice, Modifier.padding(top = 14.dp))
    }
}

/**
 * The connect and sign-in layout (onboarding.css:24-74): the onboarding pools behind an e3 panel 736 px wide, r 20 px,
 * a hairline and a deep shadow; the mark, the title and its lead (or the server line), then the form.
 */
@Composable
private fun StartFrame(title: String, subtitle: String?, server: String? = null, content: @Composable androidx.compose.foundation.layout.ColumnScope.() -> Unit) {
    Box(Modifier.fillMaxSize().onboardingPools(), contentAlignment = Alignment.Center) {
        val shape = RoundedCornerShape(10.dp)
        Column(
            Modifier.width(368.dp).shadow(24.dp, shape).background(Palette.Surface3, shape).border(0.5.dp, Palette.Hairline, shape).padding(24.dp),
        ) {
            Image(painterResource(R.drawable.snacks_mark), contentDescription = null, modifier = Modifier.size(32.dp).clip(RoundedCornerShape(24)))
            Spacer(Modifier.height(14.dp))
            Text(title, style = MaterialTheme.typography.headlineMedium.copy(fontWeight = androidx.compose.ui.text.font.FontWeight.Bold), color = Palette.Text)
            if (subtitle != null) {
                Spacer(Modifier.height(6.dp))
                Text(subtitle, style = MaterialTheme.typography.bodyMedium, color = Palette.Text2)
            }
            if (server != null && subtitle == null) {
                Spacer(Modifier.height(6.dp))
                Row(verticalAlignment = Alignment.CenterVertically) {
                    com.snacks.player.tv.ui.SnacksIcon("server", Palette.Text2, 11.dp, stroke = 1.dp)
                    Spacer(Modifier.width(6.dp))
                    Text(server, style = MaterialTheme.typography.bodyMedium, color = Palette.Text2)
                }
            }
            Spacer(Modifier.height(20.dp))
            content()
        }
    }
}

/** The onboarding backdrop (onboarding.css:24-33): violet, blue and pink pools of light over the canvas. */
private fun Modifier.onboardingPools(): Modifier = drawBehind {
    drawRect(Palette.Canvas)
    fun pool(color: Color, x: Float, y: Float, rx: Float) = drawRect(
        androidx.compose.ui.graphics.Brush.radialGradient(0f to color, 0.7f to Color.Transparent, center = androidx.compose.ui.geometry.Offset(size.width * x, size.height * y), radius = size.width * rx),
    )
    pool(Color(0x4D6A2BD9), 0.18f, 0.22f, 0.42f)
    pool(Color(0x2E2860D2), 0.84f, 0.78f, 0.38f)
    pool(Color(0x14D648A0), 0.70f, 0.18f, 0.30f)
}

/* ======================= Profiles and PIN ======================= */

class ProfilesViewModel(private val graph: AppGraph) : ViewModel() {
    data class State(
        val pinFor: User? = null,
        val pad: PinPadModel = PinPadModel(),
        val busyId: Int? = null,
        val error: String? = null,
        /** The wait under way is Cancel's (Back, or the Cancel button: the profile that was watching coming back). */
        val cancelling: Boolean = false,
    )

    private val _state = MutableStateFlow(State())
    val state: StateFlow<State> = _state.asStateFlow()

    /** [user] picked; [cancel]: by Cancel (Back, or the Cancel button), not by Select on a profile (the watching one too). */
    fun pick(user: User, cancel: Boolean = false) {
        if (_state.value.busyId != null) return
        if (user.hasPin) {
            _state.update { it.copy(pinFor = user, pad = PinPadModel(length = user.pinLength), error = null) }
            return
        }
        _state.update { it.copy(busyId = user.id, error = null, cancelling = cancel) }
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            try {
                graph.auth.activate(user.id, null)
            } catch (error: ApiException) {
                if (error.code == "pin_required") {
                    _state.update { it.copy(pinFor = user.copy(hasPin = true), pad = PinPadModel(length = user.pinLength)) }
                } else {
                    _state.update { it.copy(error = error.message) }
                }
            } finally {
                _state.update { it.copy(busyId = null, cancelling = false) }
                // However the wait ended but with this profile in (failed, asked a PIN, cut short): a Back held for the
                // screen coming back goes nowhere.
                if (graph.auth.state.value.active?.id != user.id) com.snacks.player.tv.ui.HeldBack.pending = false
            }
        }
    }

    /** A digit in; the last digit of a PIN of known length submits it at once (one try per whole PIN). */
    fun press(digit: Char) {
        val before = _state.value.pad
        _state.update { it.copy(pad = it.pad.press(digit, System.currentTimeMillis())) }
        val after = _state.value.pad
        if (after != before && after.complete) submit()
    }
    fun erase() = _state.update { it.copy(pad = it.pad.erase()) }
    fun tick() = _state.update { it.copy(pad = it.pad.tick(System.currentTimeMillis())) }
    fun closePin() = _state.update { it.copy(pinFor = null, pad = PinPadModel()) }

    fun submit() {
        val current = _state.value
        val user = current.pinFor ?: return
        if (!current.pad.canSubmit(System.currentTimeMillis())) return
        val pin = current.pad.digits
        _state.update { it.copy(pad = it.pad.submitted()) }
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            try {
                graph.auth.activate(user.id, pin)
            } catch (error: ApiException) {
                _state.update { it.copy(pad = it.pad.failed(error.code, error.message, error.retryAfterSeconds, System.currentTimeMillis())) }
                // A miss at a known length: the PIN may have changed length since the list was read. Read it again; a new
                // length is the pad's from the next try.
                if (current.pad.knownLength != null && (error.code == "pin_invalid" || error.code == "pin_required")) {
                    graph.auth.refreshProfiles()
                    val fresh = graph.auth.state.value.profiles.firstOrNull { it.id == user.id }
                    if (fresh != null && fresh.pinLength != user.pinLength) {
                        _state.update { now -> if (now.pinFor?.id == user.id) now.copy(pinFor = fresh, pad = now.pad.copy(length = fresh.pinLength)) else now }
                    }
                }
            }
        }
    }

    fun signOut() {
        graph.auth.signOut()
    }

    /** Reads the device's profiles from the server again: one added, removed or made a household profile since shows at once. */
    fun refreshProfiles() {
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) { graph.auth.refreshProfiles() }
    }
}

@Composable
fun ProfilesScreen(graph: AppGraph) {
    val vm = viewModel { ProfilesViewModel(graph) }
    val state by vm.state.collectAsState()
    val auth by graph.auth.state.collectAsState()
    // Every time the picker shows (launch, Switch profile, a profile signed out), never only the list saved at sign-in.
    LaunchedEffect(Unit) { vm.refreshProfiles() }

    val pinUser = state.pinFor
    // The desktop's onboarding backdrop (onboarding.css:24-33): violet, blue and pink pools of light over the canvas.
    Box(
        Modifier.fillMaxSize().drawBehind {
            drawRect(Palette.Canvas)
            fun pool(color: Color, x: Float, y: Float, rx: Float) = drawRect(
                androidx.compose.ui.graphics.Brush.radialGradient(0f to color, 0.7f to Color.Transparent, center = androidx.compose.ui.geometry.Offset(size.width * x, size.height * y), radius = size.width * rx),
            )
            pool(Color(0x4D6A2BD9), 0.18f, 0.22f, 0.42f)
            pool(Color(0x2E2860D2), 0.84f, 0.78f, 0.38f)
            pool(Color(0x14D648A0), 0.70f, 0.18f, 0.30f)
        },
    ) {
        Box(Modifier.fillMaxSize().then(if (pinUser != null) Modifier.focusProperties { canFocus = false } else Modifier)) {
            PickerBody(graph, vm, state, auth, interactive = pinUser == null)
        }
        // Switching (Cancel shown): Back is Cancel, back to the profile that was watching (its PIN asked if it has one).
        val previous = auth.previous?.takeIf { previous -> auth.profiles.any { it.id == previous.id } }
        BackHandler(enabled = pinUser == null && previous != null) {
            // Back again while that Cancel waits for the server: it is the Back of the screen coming back (HeldBack). While
            // a profile picked by Select is coming in (the watching one too), Back does nothing.
            val now = vm.state.value
            when {
                now.busyId == null -> previous?.let { vm.pick(it, cancel = true) }
                now.cancelling -> com.snacks.player.tv.ui.HeldBack.pending = true
                else -> Unit
            }
        }
        if (pinUser != null) {
            BackHandler { vm.closePin() }
            // The PIN sheet over the picker, dimmed far enough that the picker's headline no longer reads around it (the
            // desktop blurs it instead; Compose blur needs Android 12, Fire OS 7 is 9).
            Box(Modifier.fillMaxSize().background(Color(0xE6040507)))
            PinPad(pinUser, state.pad, vm)
        }
    }
}

@Composable
private fun PickerBody(graph: AppGraph, vm: ProfilesViewModel, state: ProfilesViewModel.State, auth: com.snacks.player.tv.auth.AuthState, interactive: Boolean) {
    Column(Modifier.fillMaxSize().padding(start = 48.dp, end = 48.dp, top = 48.dp, bottom = 16.dp), horizontalAlignment = Alignment.CenterHorizontally) {
        Spacer(Modifier.height(40.dp))
        Image(painterResource(R.drawable.snacks_mark), contentDescription = null, modifier = Modifier.size(44.dp))
        Spacer(Modifier.height(18.dp))
        Text("Who’s watching?", style = com.snacks.player.tv.ui.Type.DisplayXl, color = Palette.Text)
        Spacer(Modifier.height(40.dp))
        // The tiles: a pitch of about 295 px as on the desktop (onboarding.css:201-221), wide enough for a whole name.
        val startAt = auth.profiles.indexOfFirst { it.id == auth.previous?.id }.coerceAtLeast(0)
        Row(horizontalArrangement = Arrangement.spacedBy(17.dp)) {
            auth.profiles.forEachIndexed { index, user ->
                // Profile avatars 192 px (96 dp) resting at ×.9 (onboarding.css:186); names title-sm 27 px.
                // The profile light (onboarding.css:243-253): a soft pool of the avatar's own colour behind the current one.
                var lit by remember { mutableStateOf(false) }
                // The light's colour: the avatar's, clamped to OKLCH L .62–.78, C .06–.17 (onboarding.css:214-216).
                val glow = remember(user.avatar.color) {
                    com.snacks.player.tv.ui.parseColor(user.avatar.color)?.let { Color(com.snacks.player.tv.data.Hue.light(it.toArgb().toLong() and 0xFFFFFFFFL)) } ?: Palette.Accent
                }
                val light by androidx.compose.animation.core.animateFloatAsState(if (lit) 1f else 0f, androidx.compose.animation.core.tween(500), label = "light")
                Column(
                    horizontalAlignment = Alignment.CenterHorizontally,
                    // (As wide as its name at the text size: the name is never cut.)
                    modifier = Modifier.width(130.dp.withText()).drawBehind {
                        if (light > 0f) {
                            // Closest-side, .42 → .14 at 55 % → clear, over the avatar plus 38 % each side, 10 % low.
                            val center = androidx.compose.ui.geometry.Offset(size.width / 2, 48.dp.toPx() + 8.dp.toPx())
                            val radius = 84.dp.toPx()
                            drawCircle(
                                androidx.compose.ui.graphics.Brush.radialGradient(
                                    0f to glow.copy(alpha = 0.42f * light), 0.55f to glow.copy(alpha = 0.14f * light), 1f to Color.Transparent,
                                    center = center, radius = radius,
                                ),
                                radius = radius, center = center,
                            )
                        }
                    },
                ) {
                    FocusSurface(
                        onClick = { vm.pick(user) },
                        shape = CircleShape,
                        focusedScale = 1.1f,
                        container = Color.Transparent,
                        modifier = Modifier.size(96.dp).initialFocus(interactive && index == startAt).onFocusChanged { lit = it.isFocused }.debugFocus { "profile ${user.name}" },
                    ) {
                        // At rest the avatars are dimmer (.7); the current one is full (onboarding.css:233-241, 293).
                        Box(Modifier.graphicsLayer { alpha = 0.7f + 0.3f * light }) { Avatar(user, 96.dp) }
                    }
                    Spacer(Modifier.height(14.dp))
                    // The name: title-sm semibold, text-2 at rest and white when current (onboarding.css:224, 297-299).
                    CutText(user.name, style = MaterialTheme.typography.titleMedium.copy(fontSize = 13.65.sp, fontWeight = androidx.compose.ui.text.font.FontWeight.SemiBold), color = if (lit) Palette.Text else Palette.Text2, maxLines = 1, textAlign = TextAlign.Center)
                    // The meta line (onboarding.css:300-308): a lock and PIN for a PIN profile, a Restricted badge for a
                    // profile with content limits. (No "Watching now": the picker only shows with nothing playing on this TV,
                    // so it would never be true here.)
                    Row(Modifier.padding(top = 6.dp), verticalAlignment = Alignment.CenterVertically) {
                        if (user.hasPin) {
                            LockGlyph(Palette.Text2)
                            Spacer(Modifier.width(4.dp))
                            Text("PIN", style = MaterialTheme.typography.labelMedium, color = Palette.Text2)
                        }
                        if (user.restricted) {
                            Spacer(Modifier.width(6.dp))
                            Text(
                                "Restricted",
                                modifier = Modifier.border(1.dp, Palette.Text3, RoundedCornerShape(4.dp)).padding(horizontal = 4.dp, vertical = 1.dp),
                                style = MaterialTheme.typography.labelSmall,
                                color = Palette.Text2,
                            )
                        }
                        if (!user.hasPin && !user.restricted) Text(" ", style = MaterialTheme.typography.labelMedium)
                    }
                    if (state.busyId == user.id) Spinner(Modifier.padding(top = 6.dp), size = 22.dp)
                }
            }
            // Add profile (profiles.js): the dashed circle with a plus; it opens the sign-in step for another account.
            Column(horizontalAlignment = Alignment.CenterHorizontally, modifier = Modifier.width(130.dp)) {
                FocusSurface(
                    onClick = { graph.auth.beginAddAccount() },
                    shape = CircleShape,
                    focusedScale = 1.1f,
                    container = Color.Transparent,
                    modifier = Modifier.size(96.dp).debugFocus("Add profile"),
                    seeThrough = true,
                ) {
                    androidx.compose.foundation.Canvas(Modifier.fillMaxSize()) {
                        val stroke = 1.5.dp.toPx()
                        drawCircle(
                            Palette.Text3, radius = size.minDimension / 2 - stroke,
                            style = androidx.compose.ui.graphics.drawscope.Stroke(stroke, pathEffect = androidx.compose.ui.graphics.PathEffect.dashPathEffect(floatArrayOf(6.dp.toPx(), 5.dp.toPx()))),
                        )
                        val c = center
                        val arm = 11.dp.toPx()
                        drawLine(Palette.Text2, androidx.compose.ui.geometry.Offset(c.x - arm, c.y), androidx.compose.ui.geometry.Offset(c.x + arm, c.y), stroke)
                        drawLine(Palette.Text2, androidx.compose.ui.geometry.Offset(c.x, c.y - arm), androidx.compose.ui.geometry.Offset(c.x, c.y + arm), stroke)
                    }
                }
                Spacer(Modifier.height(14.dp))
                CutText("Add profile", style = MaterialTheme.typography.titleMedium.copy(fontSize = 13.65.sp, fontWeight = androidx.compose.ui.text.font.FontWeight.SemiBold), color = Palette.Text2, maxLines = 1, textAlign = TextAlign.Center)
                Text(" ", style = MaterialTheme.typography.labelMedium)
            }
        }
        ErrorText(state.error ?: auth.notice, Modifier.padding(top = 18.dp))
        // Switching: Cancel returns to the profile that was watching (profiles.js:359-363, a ghost button).
        auth.previous?.let { previous ->
            if (auth.profiles.any { it.id == previous.id }) {
                Spacer(Modifier.height(30.dp))
                PillButton("Cancel", onClick = { vm.pick(previous, cancel = true) }, ghost = true)
            }
        }
        Spacer(Modifier.weight(1f))
        // The footer (profiles.js:365-368): the server ("Snacks · 127.0.0.1:7580") and Change server.
        Row(verticalAlignment = Alignment.CenterVertically) {
            ServerGlyph(Palette.Text3)
            Spacer(Modifier.width(6.dp))
            val host = auth.serverUrl?.substringAfter("://")?.trimEnd('/') ?: ""
            Text(listOf(auth.serverName.ifBlank { "Snacks" }, host).filter { it.isNotBlank() }.joinToString(" · "), style = MaterialTheme.typography.bodyMedium, color = Palette.Text3)
            Spacer(Modifier.width(4.dp))
            // A quiet link, as the desktop footer's (profiles.js:365-368).
            PillButton("Change server", onClick = { graph.auth.forgetServer() }, ghost = true)
        }
    }
}

@Composable
private fun LockGlyph(color: Color) {
    androidx.compose.foundation.Canvas(Modifier.size(9.dp)) {
        val stroke = 1.1.dp.toPx()
        drawArc(color, 180f, 180f, false, topLeft = androidx.compose.ui.geometry.Offset(size.width * 0.22f, 0f), size = androidx.compose.ui.geometry.Size(size.width * 0.56f, size.height * 0.7f), style = androidx.compose.ui.graphics.drawscope.Stroke(stroke))
        drawRoundRect(color, topLeft = androidx.compose.ui.geometry.Offset(0f, size.height * 0.42f), size = androidx.compose.ui.geometry.Size(size.width, size.height * 0.58f), cornerRadius = androidx.compose.ui.geometry.CornerRadius(1.5.dp.toPx()), style = androidx.compose.ui.graphics.drawscope.Stroke(stroke))
    }
}

@Composable
private fun ServerGlyph(color: Color) {
    androidx.compose.foundation.Canvas(Modifier.size(11.dp)) {
        val stroke = 1.1.dp.toPx()
        val h = size.height * 0.42f
        drawRoundRect(color, topLeft = androidx.compose.ui.geometry.Offset(0f, 0f), size = androidx.compose.ui.geometry.Size(size.width, h), cornerRadius = androidx.compose.ui.geometry.CornerRadius(2.dp.toPx()), style = androidx.compose.ui.graphics.drawscope.Stroke(stroke))
        drawRoundRect(color, topLeft = androidx.compose.ui.geometry.Offset(0f, size.height - h), size = androidx.compose.ui.geometry.Size(size.width, h), cornerRadius = androidx.compose.ui.geometry.CornerRadius(2.dp.toPx()), style = androidx.compose.ui.graphics.drawscope.Stroke(stroke))
    }
}

@OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
@Composable
private fun PinPad(user: User, pad: PinPadModel, vm: ProfilesViewModel) {
    var now by remember { mutableLongStateOf(System.currentTimeMillis()) }
    LaunchedEffect(pad.lockedUntilMs) {
        while (pad.lockedUntilMs > System.currentTimeMillis()) {
            delay(250)
            now = System.currentTimeMillis()
            vm.tick()
        }
        now = System.currentTimeMillis()
    }
    val lock = pad.lockSeconds(now)

    Box(
        Modifier.fillMaxSize().onPreviewKeyEvent { event ->
            if (event.type != KeyEventType.KeyDown) return@onPreviewKeyEvent false
            val digit = DIGIT_KEYS[event.key]
            when {
                digit != null -> { vm.press(digit); true }
                event.key == Key.Backspace || event.key == Key.Delete -> { vm.erase(); true }
                else -> false
            }
        },
        contentAlignment = Alignment.Center,
    ) {
        // The desktop's PIN dialog (components.css:1400, TV): a panel (e3, r 20 px) with the avatar, the name, "Enter your
        // PIN", the dots, and round 96 px keys that take the white platter when current.
        // The PIN sheet (components.css:1346-1420): 24 rem wide on the popover surface, washed from the top in the
        // profile's own colour; × closes it.
        val tint = remember(user.avatar.color) { com.snacks.player.tv.ui.parseColor(user.avatar.color) ?: Palette.Accent }
        // The dialogs' panel ("Exit Snacks?"): 16 dp corners, the hairline, the deep shadow.
        val sheet = RoundedCornerShape(16.dp)
        Box(Modifier.width(276.dp)) {
        Column(
            Modifier.fillMaxWidth().shadow(24.dp, sheet).clip(sheet)
                .background(Palette.Surface3)
                .drawBehind {
                    drawRect(androidx.compose.ui.graphics.Brush.radialGradient(
                        0f to tint.copy(alpha = 0.2f), 0.75f to Color.Transparent,
                        center = androidx.compose.ui.geometry.Offset(size.width / 2, 0f), radius = size.width * 0.9f,
                    ))
                }
                .border(0.5.dp, Palette.Hairline, sheet).padding(top = 23.dp, bottom = 17.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
        ) {
            Avatar(user, 42.dp)
            Spacer(Modifier.height(10.dp))
            Text(user.name, style = MaterialTheme.typography.titleMedium.copy(fontSize = 14.sp, fontWeight = androidx.compose.ui.text.font.FontWeight.Bold), color = Palette.Text)
            Spacer(Modifier.height(8.dp))
            Text("Enter your PIN", style = MaterialTheme.typography.bodyMedium, color = Palette.Text2)
            Spacer(Modifier.height(14.dp))
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.height(10.dp)) {
                val shown = pad.knownLength ?: maxOf(PinPadModel.MIN, pad.digits.length)
                repeat(shown) { i ->
                    val filled = i < pad.digits.length
                    Box(
                        Modifier.size(7.dp).clip(CircleShape)
                            .background(if (filled) Color.White else Color.Transparent)
                            .border(1.dp, if (filled) Color.White else Color(0x73FFFFFF), CircleShape),
                    )
                }
            }
            Spacer(Modifier.height(10.dp))
            Text(
                when {
                    lock > 0 -> "${pad.message} Try again in $lock s."
                    pad.message.isNotEmpty() -> pad.message
                    else -> " "
                },
                style = MaterialTheme.typography.bodyMedium,
                color = if (pad.message.isNotEmpty()) Palette.Danger else Palette.Text3,
            )
            Spacer(Modifier.height(14.dp))
            // A PIN of known length unlocks by itself: no →, ⌫ on the right of 0 and the left place empty.
            val rows = listOf("123", "456", "789", if (pad.knownLength != null) "_0<" else "<0>")
            rows.forEachIndexed { r, keys ->
                Row(horizontalArrangement = Arrangement.spacedBy(14.dp), modifier = Modifier.padding(bottom = 9.dp)) {
                    keys.forEachIndexed { c, key ->
                        if (key == '_') {
                            Box(Modifier.size(48.dp))
                        } else {
                            val label = when (key) { '<' -> "⌫"; '>' -> "→"; else -> key.toString() }
                            val action: () -> Unit = when (key) {
                                '<' -> vm::erase
                                '>' -> vm::submit
                                else -> { { vm.press(key) } }
                            }
                            // Keys (components.css:1404-1430): a .12 platter with a hairline ring; ⌫ quiet (no platter, text-2);
                            // → the primary (a brighter .22 platter); the current key takes the white platter, dark label.
                            val rest = when (key) { '<' -> Color.Transparent; '>' -> Color(0x38FFFFFF); else -> Color(0x1FFFFFFF) }
                            // Keys never rest smaller, rise or cast a shadow: only the white platter fades in.
                            FocusSurface(
                                onClick = action,
                                shape = CircleShape,
                                restScale = 1f,
                                lift = false,
                                look = "key",
                                container = rest,
                                focusedContainer = Palette.Platter,
                                focusedContent = Palette.OnPlatter,
                                modifier = Modifier.size(48.dp).initialFocus(r == 0 && c == 0)
                                    // (Nothing left of 0: Left from 0 goes nowhere, never up to 7.)
                                    .then(if (key == '0' && pad.knownLength != null) Modifier.focusProperties { left = androidx.compose.ui.focus.FocusRequester.Cancel } else Modifier)
                                    .then(if (key == '<') Modifier else Modifier.border(0.5.dp, Palette.Hairline, CircleShape)),
                            ) {
                                Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                                    val ink = androidx.tv.material3.LocalContentColor.current
                                    when (key) {
                                        '<' -> com.snacks.player.tv.ui.SnacksIcon("backspace", if (ink == Palette.Text) Palette.Text2 else ink, 14.dp)
                                        '>' -> com.snacks.player.tv.ui.SnacksIcon("arrow-right", ink, 14.dp)
                                        else -> Text(label, style = MaterialTheme.typography.titleMedium.copy(fontSize = 17.3.sp, fontWeight = androidx.compose.ui.text.font.FontWeight.Medium, fontFeatureSettings = "tnum"), color = ink)
                                    }
                                }
                            }
                        }
                    }
                }
            }
            if (pad.busy) Spinner(size = 24.dp)
        }
        // × (the sheet header's close, top right).
        val presses = androidx.compose.runtime.remember { androidx.compose.foundation.interaction.MutableInteractionSource() }
        androidx.tv.material3.Surface(
            onClick = vm::closePin,
            interactionSource = presses,
            modifier = Modifier.align(Alignment.TopEnd).padding(8.dp).size(24.dp).pressGuard(presses, vm::closePin),
            shape = androidx.tv.material3.ClickableSurfaceDefaults.shape(shape = CircleShape),
            colors = androidx.tv.material3.ClickableSurfaceDefaults.colors(containerColor = Color(0x29FFFFFF), focusedContainerColor = Palette.Platter),
        ) {
            Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                Text("\u2715", style = MaterialTheme.typography.labelMedium, color = androidx.tv.material3.LocalContentColor.current)
            }
        }
        }
    }
}

private val DIGIT_KEYS = mapOf(
    Key.Zero to '0', Key.One to '1', Key.Two to '2', Key.Three to '3', Key.Four to '4',
    Key.Five to '5', Key.Six to '6', Key.Seven to '7', Key.Eight to '8', Key.Nine to '9',
    Key.NumPad0 to '0', Key.NumPad1 to '1', Key.NumPad2 to '2', Key.NumPad3 to '3', Key.NumPad4 to '4',
    Key.NumPad5 to '5', Key.NumPad6 to '6', Key.NumPad7 to '7', Key.NumPad8 to '8', Key.NumPad9 to '9',
)
