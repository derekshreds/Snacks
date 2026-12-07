package com.snacks.player.tv.ui.settings

import com.snacks.player.tv.ui.CutText
import com.snacks.player.tv.ui.rowTrailing
import kotlinx.coroutines.sync.withLock
import com.snacks.player.tv.ui.pressGuard
import com.snacks.player.tv.ui.requestFocusIfAttached
import com.snacks.player.tv.ui.debugFocus
import com.snacks.player.tv.ui.fadeBottomEdge
import com.snacks.player.tv.ui.fadeTopEdge
import androidx.compose.foundation.border
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.unit.dp
import androidx.compose.ui.draw.drawBehind
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.size
import androidx.compose.runtime.setValue
import androidx.compose.runtime.remember
import androidx.compose.runtime.mutableStateOf
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.focus.focusProperties
import androidx.compose.foundation.focusGroup
import com.snacks.player.tv.ui.focusHandle
import com.snacks.player.tv.ui.orDefault
import com.snacks.player.tv.ui.isAttached
import androidx.compose.ui.unit.em
import androidx.compose.ui.unit.sp
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import androidx.lifecycle.viewmodel.compose.viewModel
import androidx.tv.material3.LocalContentColor
import androidx.tv.material3.MaterialTheme
import androidx.tv.material3.Text
import com.snacks.player.tv.AppGraph
import com.snacks.player.tv.BuildConfig
import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.Preferences
import com.snacks.player.tv.data.Choice
import com.snacks.player.tv.data.SettingsOptions
import com.snacks.player.tv.data.SubtitleStyle
import com.snacks.player.tv.ui.FocusSurface
import com.snacks.player.tv.ui.Navigator
import com.snacks.player.tv.ui.Palette
import com.snacks.player.tv.ui.initialFocus
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import com.snacks.player.tv.ui.withText

class SettingsViewModel(private val graph: AppGraph) : ViewModel() {
    data class State(val server: Preferences? = null, val saving: Boolean = false, val error: String? = null)

    private val _state = MutableStateFlow(State())
    val state: StateFlow<State> = _state.asStateFlow()

    init {
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            try {
                val prefs = graph.media.preferences()
                _state.update { it.copy(server = prefs) }
            } catch (error: ApiException) {
                _state.update { it.copy(error = error.message) }
            }
        }
    }

    /** Server-side preferences (per profile, `PUT /me/preferences` with only what changed). */
    /** Saves asked for, the latest last: only the latest one's answer is shown (earlier ones would step the value back). */
    private var saves = 0

    /** Saves go to the server one after another, in the order asked for: two sent together could arrive the other way round. */
    private val sending = kotlinx.coroutines.sync.Mutex()

    /**
     * Server-side preferences (per profile, `PUT /me/preferences` with only what changed). The row shows the new value at
     * once ([local]), so a quick second press moves on from it, one step each, as on the TV-saved rows.
     */
    private fun saveServer(name: String, value: Any?, local: (Preferences) -> Preferences) {
        val save = ++saves
        _state.update { it.copy(server = it.server?.let(local), saving = true, error = null) }
        viewModelScope.launch(com.snacks.player.tv.LaunchFailures.handler) {
            try {
                val prefs = sending.withLock { graph.media.updatePreferences(SettingsOptions.preferenceChange(name, value)) }
                if (save == saves) _state.update { it.copy(server = prefs, saving = false) }
            } catch (error: ApiException) {
                // Not saved: the server's values again.
                val prefs = runCatching { graph.media.preferences() }.getOrNull()
                _state.update { it.copy(server = prefs ?: it.server, saving = false, error = error.message) }
            }
        }
    }

    fun toggleAutoplay() = state.value.server?.let { now -> (!now.autoplayNext).let { v -> saveServer("autoplayNext", v) { it.copy(autoplayNext = v) } } }
    fun setSubtitleMode(v: String) = saveServer("subtitleMode", v) { it.copy(subtitleMode = v) }
    fun setSubtitleType(v: String) = saveServer("subtitleType", v) { it.copy(subtitleType = v) }
    fun toggleAutoForced() = state.value.server?.autoForcedSubtitles?.let { now -> (!now).let { v -> saveServer("autoForcedSubtitles", v) { it.copy(autoForcedSubtitles = v) } } }
    fun setAudioLanguage(v: String?) = saveServer("audioLanguage", v) { it.copy(audioLanguage = v) }
    fun setSubtitleLanguage(v: String?) = saveServer("subtitleLanguage", v) { it.copy(subtitleLanguage = v) }

    /* Device-local. */
    fun setQuality(v: String) = graph.updateSettings { it.copy(quality = v) }
    fun setSize(v: String) = graph.updateSettings { it.copy(subtitleSize = v) }
    fun setBackground(v: String) = graph.updateSettings { it.copy(subtitleBackground = v) }
    fun setColor(v: String) = graph.updateSettings { it.copy(subtitleColor = v) }
    fun toggleMotion() = graph.updateSettings { it.copy(reduceMotion = !it.reduceMotion) }
    fun togglePreviews() = graph.updateSettings { it.copy(homePreviews = !it.homePreviews) }
    fun toggleSounds() = graph.updateSettings { it.copy(navigationSounds = !it.navigationSounds) }
    fun setTextSize(v: String) = graph.updateSettings { it.copy(textSize = v) }

    fun switchServer() = graph.auth.forgetServer()
    fun signOut() {
        graph.auth.signOut()
    }
}

@Composable
fun SettingsScreen(graph: AppGraph, navigator: Navigator) {
    val vm = viewModel { SettingsViewModel(graph) }
    val state by vm.state.collectAsState()
    val device by graph.settings.collectAsState()
    val auth by graph.auth.state.collectAsState()
    val server = state.server

    // The desktop's settings (views/settings.js, TV): the sections on the left (Profile, Playback, Interface, Server, About),
    // the section's rows on the right; the section follows focus, as the desktop's nav does.
    // Back from the profile picker (Cancel) to the section it was opened from, focus on its Switch profile row.
    val back = remember { graph.leftScreens.settingsBack() }
    // Opened, it shows Profile first, as the desktop's settings do (its first section).
    var section by remember { mutableStateOf(back?.let { place -> SettingsSection.entries.firstOrNull { it.name == place.section } } ?: SettingsSection.Profile) }
    val startSection = remember { section }
    val backToRow = remember { back?.fromSwitchRow == true && startSection == SettingsSection.Profile }
    // Back to a control of the bar (the avatar, for Cancel on the picker its menu opened; the "Now playing" pill): focus
    // goes back to it (its opener), not to a section.
    val opener = com.snacks.player.tv.ui.LocalOpener.current
    val backToBar = remember { com.snacks.player.tv.ui.returningToBar(opener, graph) }
    androidx.compose.runtime.LaunchedEffect(section) { graph.leftScreens.settingsNow = com.snacks.player.tv.ui.SettingsPlace(section.name, fromSwitchRow = false) }
    // Back (BackLadder): up to the top bar first (the rows back at their start), then Home.
    val pageRows = androidx.compose.foundation.lazy.rememberLazyListState()
    val topFocus = remember { androidx.compose.ui.focus.FocusRequester() }
    var barFocused by remember { mutableStateOf(false) }
    val backScope = androidx.compose.runtime.rememberCoroutineScope()
    com.snacks.player.tv.ui.PageBack(
        enabled = navigator.top.screen == com.snacks.player.tv.ui.Screen.Settings,
        onHome = false,
        atTop = { barFocused },
        toTop = {
            topFocus.requestFocusIfAttached()
            backScope.launch { pageRows.animateScrollToItem(0) }
        },
        home = {
            com.snacks.player.tv.ui.TabRequests.atTop = true
            com.snacks.player.tv.ui.TabRequests.pending.value = com.snacks.player.tv.ui.home.Tab.Home
            while (navigator.canPop) navigator.pop()
        },
        askExit = {},
    )
    // Where focus goes in Settings: Right from a section's item to its first row (nothing when it has none); Down from the
    // bar back to the row or item it left. Focus only: nothing drawn changes.
    val settingsFocus = remember { SettingsFocus() }
    androidx.compose.foundation.layout.Box(Modifier.fillMaxSize()) {
    @OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
    Row(
        Modifier.fillMaxSize().padding(start = 48.dp, top = 66.dp, end = 48.dp)
            .focusProperties {
                enter = { direction ->
                    if (direction == androidx.compose.ui.focus.FocusDirection.Down) settingsFocus.last?.orDefault() ?: androidx.compose.ui.focus.FocusRequester.Default
                    else androidx.compose.ui.focus.FocusRequester.Default
                }
                // Up out of Settings (its first row, its first section) goes to the avatar, Settings' own place in the bar,
                // not to the tab nearest above.
                exit = { direction ->
                    if (direction == androidx.compose.ui.focus.FocusDirection.Up) topFocus.orDefault() else androidx.compose.ui.focus.FocusRequester.Default
                }
            }
            .focusGroup(),
    ) {
        // Left from a section's rows comes back to that section's own item (the nearest item was another section's, and
        // the page switched to it); Up and Down within the list are unchanged.
        val navFocus = remember { SettingsSection.entries.associateWith { androidx.compose.ui.focus.FocusRequester() } }
        @OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
        Column(
            Modifier.width(150.dp)
                .focusProperties {
                    enter = { direction ->
                        if (direction == androidx.compose.ui.focus.FocusDirection.Left) navFocus.getValue(section).orDefault() else androidx.compose.ui.focus.FocusRequester.Default
                    }
                }
                .focusGroup(),
            verticalArrangement = Arrangement.spacedBy(4.dp),
        ) {
            SettingsSection.entries.forEach { entry ->
                NavItem(
                    entry.label,
                    selected = entry == section,
                    onFocused = {
                        section = entry
                        settingsFocus.last = navFocus.getValue(entry)
                    },
                    modifier = Modifier.focusHandle(navFocus.getValue(entry)).then(Modifier.initialFocus(entry == startSection && !backToRow && !backToBar))
                        .focusProperties {
                            right = if (entry == section && settingsFocus.first.isAttached) settingsFocus.first else androidx.compose.ui.focus.FocusRequester.Cancel
                        },
                )
            }
        }
        Spacer(Modifier.width(30.dp))
        val rows = pageRows
        androidx.compose.runtime.CompositionLocalProvider(LocalSettingsFocus provides settingsFocus) {
        LazyColumn(
            state = rows,
            contentPadding = PaddingValues(bottom = 160.dp),
            verticalArrangement = Arrangement.spacedBy(0.dp),
            // (Its name for the tests, which check its far edges: nothing drawn changes.)
            modifier = Modifier.weight(1f).fadeTopEdge(rows.canScrollBackward).fadeBottomEdge(rows.canScrollForward).testTag("settings-rows"),
        ) {
            // The section heading: fs-title, 34.5 px bold (settings.css:45-50).
            item(key = "title-${section.name}") { Text(section.label, style = com.snacks.player.tv.ui.Type.Display.copy(fontSize = 17.25.sp, lineHeight = 22.sp), color = Palette.Text, modifier = Modifier.padding(bottom = 12.dp)) }
            state.error?.let { item { Text(it, style = MaterialTheme.typography.bodyMedium, color = Palette.Danger) } }
            when (section) {
                SettingsSection.Profile -> {
                    // Who is watching: shown, not a control (the desktop shows the name; Switch profile is the section's first control).
                    item { SettingRow("Watching as", auth.active?.name ?: "", {}, modifier = Modifier.focusProperties { canFocus = false }, pos = Pos.First) }
                    item {
                        SettingRow(
                            "Switch profile", "",
                            {
                                graph.leftScreens.settingsNow = com.snacks.player.tv.ui.SettingsPlace(SettingsSection.Profile.name, fromSwitchRow = true)
                                graph.auth.leaveProfile()
                            },
                            modifier = Modifier.initialFocus(backToRow), pos = Pos.Last, first = true,
                        )
                    }
                }
                SettingsSection.Playback -> {
                    item { SettingRow("Default quality", SettingsOptions.label(SettingsOptions.QUALITY, device.quality), {}, pos = Pos.First, first = true, sub = "On this device for this profile. Auto picks the best quality your network allows.", menu = RowMenu.of(SettingsOptions.QUALITY, device.quality, vm::setQuality)) }
                    item { SettingRow("Autoplay next episode", server?.let { if (it.autoplayNext) "On" else "Off" } ?: "…", vm::toggleAutoplay, sub = "Starts the next episode after a short countdown.", toggle = server != null) }
                    item { SettingRow("Audio language", server?.let { SettingsOptions.languageName(it.audioLanguage, "Original language") } ?: "…", {}, sub = "Preferred when a title has several audio tracks.", menu = server?.let { now -> RowMenu(SettingsOptions.languageChoices("Original language"), now.audioLanguage) { vm.setAudioLanguage(it) } }) }
                    item { SettingRow("Subtitles", server?.let { SettingsOptions.label(SettingsOptions.SUBTITLE_MODE, it.subtitleMode) } ?: "…", {}, menu = server?.let { now -> RowMenu.of(SettingsOptions.SUBTITLE_MODE, now.subtitleMode, vm::setSubtitleMode) }) }
                    item { SettingRow("Subtitle language", server?.let { SettingsOptions.languageName(it.subtitleLanguage, "Same as audio") } ?: "…", {}, menu = server?.let { now -> RowMenu(SettingsOptions.languageChoices("Same as audio"), now.subtitleLanguage) { vm.setSubtitleLanguage(it) } }) }
                    // (Auto-select forced subtitles: only from a server that has the setting.)
                    val autoForced = server?.autoForcedSubtitles
                    item { SettingRow("Preferred subtitles", server?.let { SettingsOptions.label(SettingsOptions.SUBTITLE_TYPE, it.subtitleType) } ?: "…", {}, pos = if (autoForced == null) Pos.Last else Pos.Middle, sub = "Regular, SDH or forced, in your subtitle language. The other kinds stand in when it has none.", menu = server?.let { now -> RowMenu.of(SettingsOptions.SUBTITLE_TYPE, now.subtitleType, vm::setSubtitleType) }) }
                    if (autoForced != null) {
                        item { SettingRow("Auto-select forced subtitles", if (autoForced) "On" else "Off", vm::toggleAutoForced, pos = Pos.Last, sub = "Forced subtitles translate foreign-language parts. Off: only when you pick them, so image-based ones never make your server transcode.", toggle = true) }
                    }
                    item { Section("Subtitle appearance", null) }
                    item {
                        // The desktop's subtitle preview (settings.css:89-119, settings.js:317): a 9 rem scene, two soft
                        // colour pools over a dark gradient, the sample line at the bottom, centred, padded 28.75 px, the box
                        // growing with the text; drawn by the same SubtitleCue and style function as the player's cues.
                        val remPx = with(androidx.compose.ui.platform.LocalDensity.current) { 11.5.dp.toPx() }
                        Box(
                            Modifier.padding(bottom = 8.dp).width(600.dp).heightIn(min = 103.dp)
                                .clip(RoundedCornerShape(7.dp))
                                .drawBehind {
                                    drawRect(androidx.compose.ui.graphics.Brush.linearGradient(
                                        listOf(Color(0xFF3A2A3F), Color(0xFF12161F)),
                                        start = androidx.compose.ui.geometry.Offset(size.width * 0.33f, 0f),
                                        end = androidx.compose.ui.geometry.Offset(size.width * 0.67f, size.height),
                                    ))
                                    drawRect(androidx.compose.ui.graphics.Brush.radialGradient(
                                        0f to Color(0x8CFFA652), 0.7f to Color.Transparent,
                                        center = androidx.compose.ui.geometry.Offset(size.width * 0.25f, size.height * 0.3f),
                                        radius = size.width * 0.6f,
                                    ))
                                    drawRect(androidx.compose.ui.graphics.Brush.radialGradient(
                                        0f to Color(0x8C4078DC), 0.7f to Color.Transparent,
                                        center = androidx.compose.ui.geometry.Offset(size.width * 0.8f, size.height * 0.6f),
                                        radius = size.width * 0.5f,
                                    ))
                                }
                                .padding(14.dp),
                            contentAlignment = Alignment.BottomCenter,
                        ) {
                            com.snacks.player.tv.ui.SubtitleCue(
                                androidx.compose.ui.text.AnnotatedString("The night is dark, and the city never sleeps."),
                                SubtitleStyle.preview(device, remPx),
                            )
                        }
                    }
                    item { SettingRow("Subtitle size", SettingsOptions.label(SettingsOptions.SUBTITLE_SIZE, device.subtitleSize), {}, pos = Pos.First, menu = RowMenu.of(SettingsOptions.SUBTITLE_SIZE, device.subtitleSize, vm::setSize)) }
                    item { SettingRow("Subtitle background", SettingsOptions.label(SettingsOptions.SUBTITLE_BACKGROUND, device.subtitleBackground), {}, menu = RowMenu.of(SettingsOptions.SUBTITLE_BACKGROUND, device.subtitleBackground, vm::setBackground)) }
                    item { SettingRow("Subtitle colour", SettingsOptions.label(SettingsOptions.SUBTITLE_COLOR, device.subtitleColor), {}, pos = Pos.Last, menu = RowMenu.of(SettingsOptions.SUBTITLE_COLOR, device.subtitleColor, vm::setColor)) }
                }
                SettingsSection.Interface -> {
                    // The app's text, larger or smaller, at once (the subtitles keep their own size, in Playback).
                    item {
                        SettingRow(
                            "Text size", SettingsOptions.label(SettingsOptions.TEXT_SIZE, device.textSize), {}, pos = Pos.First, first = true,
                            sub = "The app's words, on every screen. Subtitles have their own size.", menu = RowMenu.of(SettingsOptions.TEXT_SIZE, device.textSize, vm::setTextSize),
                        )
                    }
                    item { SettingRow("Previews on Home", if (device.homePreviews) "On" else "Off", vm::togglePreviews, sub = "Plays a short, silent preview when you rest on a title that has one. Never with Reduce motion.", toggle = true) }
                    item { SettingRow("Navigation sounds", if (device.navigationSounds) "On" else "Off", vm::toggleSounds, sub = "A soft tick as the remote moves the cursor. The TV's own Navigation sounds setting also applies.", toggle = true) }
                    item { SettingRow("Reduce motion", if (device.reduceMotion) "On" else "Off", vm::toggleMotion, pos = Pos.Last, sub = "Turns off animations and transitions.", toggle = true) }
                }
                SettingsSection.Server -> {
                    item { SettingRow("Connected to", auth.serverName.ifBlank { auth.serverUrl ?: "" }, {}, pos = Pos.First, first = true, sub = auth.serverUrl) }
                    item { SettingRow("Switch server", "", vm::switchServer) }
                    item { SettingRow("Sign out of this TV", "", vm::signOut, pos = Pos.Last) }
                }
                SettingsSection.About -> {
                    item { AboutGroup() }
                }
            }
        }
        }
    }
    com.snacks.player.tv.ui.PageTopBar(graph, navigator, null, solid = true, topFocus = topFocus, onBarFocus = { barFocused = it }, sidewaysGuard = false)
    }
}

/** Settings' focus routes: the shown section's first row, and the row or section item that had focus last. */
internal class SettingsFocus {
    val first = androidx.compose.ui.focus.FocusRequester()
    var last: androidx.compose.ui.focus.FocusRequester? = null
}

private val LocalSettingsFocus = androidx.compose.runtime.staticCompositionLocalOf<SettingsFocus?> { null }

private enum class SettingsSection(val label: String) {
    Profile("Profile"), Playback("Playback"), Interface("Interface"), Server("Server"), About("About"),
}

/** A section in the settings nav: the current one on a platter; the focused one on the white platter. */
@Composable
private fun NavItem(label: String, selected: Boolean, onFocused: () -> Unit, modifier: Modifier = Modifier) {
    var focused by remember { mutableStateOf(false) }
    val presses = androidx.compose.runtime.remember { androidx.compose.foundation.interaction.MutableInteractionSource() }
    androidx.tv.material3.Surface(
        onClick = onFocused,
        interactionSource = presses,
        modifier = modifier.fillMaxWidth().height(29.dp.withText()).pressGuard(presses, onFocused).onFocusChanged { focused = it.isFocused; if (it.isFocused) onFocused() }.debugFocus { "nav $label" },
        shape = androidx.tv.material3.ClickableSurfaceDefaults.shape(shape = RoundedCornerShape(6.dp)),
        colors = androidx.tv.material3.ClickableSurfaceDefaults.colors(
            containerColor = if (selected) Palette.PlatterSelected else Color.Transparent,
            focusedContainerColor = Palette.Platter,
            pressedContainerColor = Palette.Platter,
        ),
        scale = androidx.tv.material3.ClickableSurfaceDefaults.scale(scale = 1f, focusedScale = 1f),
    ) {
        Row(Modifier.fillMaxSize().padding(horizontal = 12.dp), verticalAlignment = Alignment.CenterVertically) {
            val ink = if (focused) Palette.OnPlatter else if (selected) Palette.Text else Palette.Text2
            // Each section's icon at .75 (settings.css:24-38).
            NAV_ICONS[label]?.let { com.snacks.player.tv.ui.SnacksIcon(it, ink.copy(alpha = 0.75f), 11.dp, stroke = 1.dp); Spacer(Modifier.width(8.dp)) }
            Text(label, style = MaterialTheme.typography.labelLarge, color = ink)
        }
    }
}

private val NAV_ICONS = mapOf("Profile" to "user", "Playback" to "film", "Interface" to "tv", "Server" to "server", "About" to "info")

/** A group heading in the desktop's caps style ("SUBTITLE APPEARANCE": caption, +0.08em, text-3). */
@Composable
private fun Section(title: String, hint: String?) {
    Column(Modifier.padding(top = 20.dp, bottom = 4.dp)) {
        Text(title.uppercase(), style = MaterialTheme.typography.labelMedium.copy(letterSpacing = 0.08.em, fontWeight = androidx.compose.ui.text.font.FontWeight.SemiBold), color = Palette.Text3)
        if (hint != null) Text(hint, style = MaterialTheme.typography.labelMedium, color = Palette.Text3)
    }
}

/**
 * One setting row (settings.js rows, TV): the name on the left and its control on the right, a select box with its
 * value and chevron, or a switch for On/Off. The row brightens (a .10 fill, never inverted, components.css:81-84) and its
 * control takes the white platter under a dark label. Select opens a value's menu (its choices, the current one
 * checked and focused; Select picks and closes it, Back closes it), or turns a switch over.
 */
/** Where a row sits in its list group: the group's corners and the hairlines between its rows. */
private enum class Pos { First, Middle, Last, Single }

@Composable
@OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
private fun SettingRow(
    title: String, value: String, onSelect: () -> Unit, modifier: Modifier = Modifier, pos: Pos = Pos.Middle, sub: String? = null, first: Boolean = false,
    /** An On/Off switch (Select turns it over), whatever its value reads. */
    toggle: Boolean = false,
    /** Its choices: Select opens them in a menu hung from its value (the current one checked and focused). */
    menu: RowMenu? = null,
) {
    var focused by remember { mutableStateOf(false) }
    var menuOpen by remember { mutableStateOf(false) }
    // Its place for Settings' focus routes ([SettingsFocus]); Right on a row stays on it (it left for the top bar's Search).
    val routes = LocalSettingsFocus.current
    val own = remember { androidx.compose.ui.focus.FocusRequester() }
    val placed = if (routes == null) Modifier else Modifier.focusHandle(own).then(if (first) Modifier.focusHandle(routes.first) else Modifier)
        .focusProperties { right = androidx.compose.ui.focus.FocusRequester.Cancel }
    val context = androidx.compose.ui.platform.LocalContext.current
    val switch = toggle
    // The menu closed (a choice, or Back): focus back on the row, as the menu hung from it (keys pressed meanwhile wait for
    // it: Transits).
    val wasOpen = remember { booleanArrayOf(false) }
    androidx.compose.runtime.LaunchedEffect(menuOpen) {
        if (menuOpen) {
            wasOpen[0] = true
            return@LaunchedEffect
        }
        if (!wasOpen[0]) return@LaunchedEffect
        wasOpen[0] = false
        try {
            for (attempt in 0 until ROW_RETURN_TRIES) {
                kotlinx.coroutines.delay(ROW_RETURN_STEP_MS)
                if (focused) break
                own.requestFocusIfAttached()
            }
        } finally {
            com.snacks.player.tv.ui.Transits.focusBack()
        }
    }
    // One list group (components.css:1505-1547): r 14 px, a translucent fill, hairline dividers; the current row brightens
    // with the row-current fill (never inverted) and its control takes the white platter.
    val r = 7.dp
    val shape = when (pos) {
        Pos.First -> RoundedCornerShape(topStart = r, topEnd = r)
        Pos.Last -> RoundedCornerShape(bottomStart = r, bottomEnd = r)
        Pos.Single -> RoundedCornerShape(r)
        Pos.Middle -> RoundedCornerShape(0.dp)
    }
    Box(Modifier.width(600.dp).background(Color(0x0BFFFFFF), shape)) {
        if (pos == Pos.Middle || pos == Pos.Last) Box(Modifier.padding(start = 15.dp).fillMaxWidth().height(0.5.dp).background(Palette.Hairline))
        FocusSurface(
            onClick = { if (menu != null) menuOpen = true else onSelect() },
            modifier = modifier.fillMaxWidth().then(placed).onFocusChanged {
                if (it.isFocused != focused) com.snacks.player.tv.ui.DebugFocus.mark(context, title, it.isFocused)
                focused = it.isFocused
                if (it.isFocused) routes?.last = own
            },
            focusedScale = 1f,
            look = "row",
            container = Color.Transparent,
            focusedContainer = Palette.RowCurrent,
            focusedContent = Palette.Text,
            shape = shape,
        ) {
            // Rows 98 px tall with a description, 94 px without (components.css:1521-1547).
            Row(Modifier.fillMaxWidth().heightIn(min = 47.dp).padding(horizontal = 15.dp, vertical = 10.dp), verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text(title, style = MaterialTheme.typography.bodyMedium.copy(fontWeight = androidx.compose.ui.text.font.FontWeight.SemiBold), color = Palette.Text)
                    if (sub != null) CutText(sub, modifier = Modifier.padding(top = 2.dp), style = MaterialTheme.typography.labelMedium.copy(fontSize = 10.sp, lineBreak = androidx.compose.ui.text.style.LineBreak.Heading), color = Palette.Text3, maxLines = 2)
                }
                Spacer(Modifier.width(12.dp))
                when {
                    switch -> Switch(on = value == "On")
                    value.isNotEmpty() && pos != Pos.Single && title in READ_ONLY -> CutText(value, Modifier.rowTrailing(), style = MaterialTheme.typography.bodyMedium, color = Palette.Text2, maxLines = 1)
                    value.isNotEmpty() -> Row(
                        Modifier.rowTrailing().width(161.dp.withText()).height(29.dp.withText())
                            .background(if (focused) Palette.Platter else Palette.PlatterRest, RoundedCornerShape(6.dp))
                            .padding(horizontal = 12.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        CutText(value, style = MaterialTheme.typography.bodyMedium, color = if (focused) Palette.OnPlatter else Palette.Text, maxLines = 1, modifier = Modifier.weight(1f))
                        com.snacks.player.tv.ui.SnacksIcon("chevron-down", if (focused) Palette.OnPlatter else Palette.Text2, 12.dp, stroke = 1.dp)
                        // Its choices, the app's menu hung from the value (as the desktop's select opens under it).
                        if (menuOpen && menu != null) {
                            com.snacks.player.tv.ui.MenuPopover(
                                label = title,
                                entries = menu.choices.map { (choice, label) -> com.snacks.player.tv.ui.MenuEntry(label, checked = choice == menu.current) { if (choice != menu.current) menu.pick(choice) } },
                                onDismiss = {
                                    com.snacks.player.tv.ui.Transits.focusGoingBack(ROW_RETURN_TRIES * ROW_RETURN_STEP_MS + 120L)
                                    menuOpen = false
                                },
                                alignEnd = true,
                                // (Between the top bar and the screen's foot: a long list never runs off the top.)
                                onScreen = true,
                            )
                        }
                    }
                }
            }
        }
    }
}

/** A row's choices for its menu ([SettingRow]): each value (null: none, a language row's first) and its label. */
private class RowMenu(val choices: List<Pair<String?, String>>, val current: String?, val pick: (String?) -> Unit) {
    companion object {
        /** The choices of [options], [current] checked; a pick sets it. */
        fun of(options: List<com.snacks.player.tv.data.Choice>, current: String, set: (String) -> Unit) =
            RowMenu(options.map { it.value to it.label }, options.firstOrNull { it.value == current }?.value ?: options.first().value) { choice -> choice?.let(set) }
    }
}

/** How often, and how far apart, a row asks for focus back after its menu closed (the menu's window going first). */
private const val ROW_RETURN_TRIES = 12
private const val ROW_RETURN_STEP_MS = 40L

/** Rows that show a value without a control (no select box). */
private val READ_ONLY = setOf("Watching as", "Connected to")

/** An On/Off switch: violet when on (accent is for toggles, progress and checks; never focus). */
@Composable
private fun Switch(on: Boolean) {
    Box(
        Modifier.width(24.dp).height(14.dp).clip(RoundedCornerShape(50)).background(if (on) Palette.AccentDeep else Palette.Surface4),
        contentAlignment = if (on) Alignment.CenterEnd else Alignment.CenterStart,
    ) {
        Box(Modifier.padding(2.dp).size(10.dp).clip(RoundedCornerShape(50)).background(Color.White))
    }
}

/**
 * About (settings.js:368-379): one list group with the app ("Snacks for Fire TV" on a Fire TV, "Snacks for Android TV" on any
 * other TV: DeviceIdentity; its version and platform, the mark at the right) and the TMDB credit: the TMDB logo and "This
 * product uses the TMDB API but is not endorsed or certified by TMDB." as TMDB's API terms ask of every app showing its data.
 */
@Composable
private fun AboutGroup() {
    val shape = RoundedCornerShape(7.dp)
    Column(
        Modifier.fillMaxWidth().clip(shape).background(Color(0x0DFFFFFF)).border(0.5.dp, Palette.Hairline, shape),
    ) {
        Row(Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 10.dp), verticalAlignment = Alignment.CenterVertically) {
            Column(Modifier.weight(1f)) {
                Text(com.snacks.player.tv.auth.DeviceIdentity.productName(), style = MaterialTheme.typography.titleSmall, color = Palette.Text)
                Text(
                    "Version ${BuildConfig.VERSION_NAME} · ${com.snacks.player.tv.auth.DeviceIdentity.osName()} (Android ${android.os.Build.VERSION.RELEASE})",
                    style = MaterialTheme.typography.labelMedium, color = Palette.Text3,
                )
            }
            androidx.compose.foundation.Image(
                androidx.compose.ui.res.painterResource(com.snacks.player.tv.R.drawable.snacks_mark), contentDescription = null,
                modifier = Modifier.size(20.dp).clip(RoundedCornerShape(24)),
            )
        }
        Box(Modifier.fillMaxWidth().padding(start = 14.dp).height(0.5.dp).background(Palette.Hairline))
        Column(Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 10.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
            androidx.compose.foundation.Image(
                androidx.compose.ui.res.painterResource(com.snacks.player.tv.R.drawable.tmdb_logo), contentDescription = "The Movie Database (TMDB)",
                modifier = Modifier.height(12.6.dp),
            )
            Text(
                "This product uses the TMDB API but is not endorsed or certified by TMDB. Movie and TV metadata and artwork come from The Movie Database.",
                style = MaterialTheme.typography.labelMedium, color = Palette.Text3,
            )
        }
    }
}

