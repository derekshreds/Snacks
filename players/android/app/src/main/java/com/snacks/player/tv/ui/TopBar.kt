package com.snacks.player.tv.ui

import androidx.compose.ui.focus.focusProperties
import androidx.compose.ui.platform.testTag
import androidx.compose.foundation.focusGroup
import androidx.compose.ui.focus.focusRequester
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.BringIntoViewSpec
import androidx.compose.foundation.gestures.LocalBringIntoViewSpec
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.itemsIndexed
import androidx.compose.foundation.lazy.grid.rememberLazyGridState
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.layout.boundsInRoot
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.onPlaced
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.em
import androidx.compose.ui.unit.sp
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import androidx.lifecycle.viewmodel.compose.viewModel
import androidx.tv.material3.Border
import androidx.tv.material3.ClickableSurfaceDefaults
import androidx.tv.material3.MaterialTheme
import androidx.tv.material3.Surface
import androidx.tv.material3.Text
import coil.compose.AsyncImage
import com.snacks.player.tv.AppGraph
import com.snacks.player.tv.R
import com.snacks.player.tv.api.ApiException
import com.snacks.player.tv.api.HomePage
import com.snacks.player.tv.api.HomeRow
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.data.Artwork
import com.snacks.player.tv.data.Catalog
import com.snacks.player.tv.ui.Ambient
import com.snacks.player.tv.ui.Avatar
import com.snacks.player.tv.ui.ErrorText
import com.snacks.player.tv.ui.FocusMemory
import com.snacks.player.tv.ui.FocusSurface
import com.snacks.player.tv.ui.LandscapeCard
import com.snacks.player.tv.ui.LocalReduceMotion
import com.snacks.player.tv.ui.Navigator
import com.snacks.player.tv.ui.Palette
import com.snacks.player.tv.ui.PillButton
import com.snacks.player.tv.ui.PlayGlyph
import com.snacks.player.tv.ui.PlayRequest
import com.snacks.player.tv.ui.PosterCard
import com.snacks.player.tv.ui.Screen
import com.snacks.player.tv.ui.Spinner
import com.snacks.player.tv.ui.home.Tab
import com.snacks.player.tv.ui.initialFocus
import com.snacks.player.tv.ui.parseColor
import com.snacks.player.tv.ui.rememberPivotSpec
import com.snacks.player.tv.ui.restoreFocus
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch

/** A tab chosen in the top bar of a page above Home: Home switches to it once the stack is back at its root. */
object TabRequests {
    /** The request is a page's last Back (its ladder): Home shows its top, the rail at its start and focus on the Home tab. */
    @Volatile var atTop = false
    val pending = kotlinx.coroutines.flow.MutableStateFlow<Tab?>(null)
}

/**
 * The bar as one focus group that refuses Right and Left coming in from the page; Up from the page lands on the page's own
 * place in the bar ([up]: its tab, else Search, else the profile), not on whichever tab is nearest; any other way in is the
 * default.
 */
@OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
private fun barEntry(up: androidx.compose.ui.focus.FocusRequester?): Modifier = Modifier
    .focusProperties {
        enter = { direction ->
            when (direction) {
                androidx.compose.ui.focus.FocusDirection.Left, androidx.compose.ui.focus.FocusDirection.Right -> androidx.compose.ui.focus.FocusRequester.Cancel
                androidx.compose.ui.focus.FocusDirection.Up -> up?.orDefault() ?: androidx.compose.ui.focus.FocusRequester.Default
                else -> androidx.compose.ui.focus.FocusRequester.Default
            }
        }
    }
    .focusGroup()

/** The start of the bar's places for focus coming back (a screen's own first focus leaves them be). */
internal const val BAR_KEY_PREFIX = "bar:"

/** The Now playing pill's place for focus coming back (the opener key of the page it opens). */
private const val NOW_PLAYING_PILL = BAR_KEY_PREFIX + "now-playing"

/** The avatar's place for focus coming back (Cancel on the profile picker left from its account menu). */
internal const val AVATAR_KEY = BAR_KEY_PREFIX + "avatar"

/**
 * Whether focus is coming back to a control of the bar (the avatar, the "Now playing" pill) that is there to take it: the
 * screen's own first focus then stands down. One no longer there (the album's queue gone meanwhile) is forgotten, and the
 * screen's own first focus goes on as usual.
 */
internal fun returningToBar(opener: OpenerMemory?, graph: AppGraph): Boolean {
    val place = opener?.key ?: return false
    if (!opener.returning || !place.startsWith(BAR_KEY_PREFIX)) return false
    val there = when (place) {
        AVATAR_KEY -> graph.auth.state.value.active != null
        NOW_PLAYING_PILL -> graph.music.state.value.active
        else -> false
    }
    if (!there) opener.done()
    return there
}

@OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
@Composable
fun TopBar(
    tab: Tab?,
    onTab: (Tab) -> Unit,
    profile: com.snacks.player.tv.api.User?,
    onProfile: () -> Unit,
    musicPlaying: Boolean,
    onSearch: () -> Unit,
    onSettings: () -> Unit,
    onNowPlaying: () -> Unit,
    searchSelected: Boolean = false,
    solid: Boolean = false,
    down: androidx.compose.ui.focus.FocusRequester? = null,
    /** The page's own place in the bar (its tab, else Search when chosen, else the profile), where Back goes first. */
    topFocus: androidx.compose.ui.focus.FocusRequester? = null,
    /** Right or Left from the page never enters the bar (every page but Settings, which keeps its bar as it was). */
    sidewaysGuard: Boolean = true,
    /** The avatar's own requester: its menu gives focus back to it as it closes. */
    profileFocus: androidx.compose.ui.focus.FocusRequester? = null,
) {
    // Transparent over a hero; solid canvas with a hairline once the page has scrolled (layout.css:44-83).
    val fill by androidx.compose.animation.core.animateFloatAsState(if (solid) 1f else 0f, androidx.compose.animation.core.tween(180), label = "bar")
    // The bar's own place (its avatar is measured from it, for the account menu).
    val barPlace = remember { arrayOfNulls<androidx.compose.ui.layout.LayoutCoordinates>(1) }
    Row(
        Modifier.onPlaced { barPlace[0] = it }.fillMaxWidth().testTag("top-bar")
            // The bar is entered from below (Up) or by the page itself (Back), never sideways: Right or Left at the end
            // of any row on the page stays where it is instead of jumping up into the bar. Up is left to the usual search
            // (the bar's buttons are its candidates as before: where Up lands is unchanged).
            .then(if (sidewaysGuard) barEntry(topFocus.takeIf { tab != null || searchSelected }) else Modifier)
            .drawBehind {
                if (fill > 0f) {
                    drawRect(Palette.Canvas.copy(alpha = fill))
                    drawRect(Palette.Hairline.copy(alpha = Palette.Hairline.alpha * fill), topLeft = androidx.compose.ui.geometry.Offset(0f, size.height - 1f), size = androidx.compose.ui.geometry.Size(size.width, 1f))
                }
            }
            // Over a page, Down goes back into its top section (the page lies under the bar, so the focus search
            // would not count it as below). Up from the bar goes nowhere: a held Up that entered it no longer carried focus
            // along it (to the Search pill, which sits a little higher than the tabs).
            .focusProperties {
                if (down != null) this.down = down.orDefault()
                up = androidx.compose.ui.focus.FocusRequester.Cancel
            }
            .padding(start = 48.dp, end = 48.dp, top = 11.dp, bottom = 11.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        // The brand: the mark (40 px) and the "snacks" wordmark (800), as the desktop top bar (layout.css).
        Image(painterResource(R.drawable.snacks_mark), contentDescription = null, modifier = Modifier.size(20.dp))
        Spacer(Modifier.width(8.dp))
        Text("snacks", style = androidx.compose.ui.text.TextStyle(fontFamily = com.snacks.player.tv.ui.Inter, fontSize = 15.sp, fontWeight = FontWeight.ExtraBold, letterSpacing = (-0.02).em), color = Palette.Text)
        Spacer(Modifier.width(28.dp))
        Tab.entries.forEach { entry ->
            TabPill(
                entry.label, selected = entry == tab, onClick = { onTab(entry) },
                modifier = (if (entry == tab && topFocus != null) Modifier.focusHandle(topFocus) else Modifier)
                    // Left on the first tab stays there (it dropped out of the bar onto the page below).
                    .then(if (entry == Tab.entries.first()) Modifier.focusProperties { left = androidx.compose.ui.focus.FocusRequester.Cancel } else Modifier),
            )
            Spacer(Modifier.width(4.dp))
        }
        Spacer(Modifier.weight(1f))
        if (musicPlaying) {
            // Back from Now Playing comes back to this pill (as to the card that opened a page).
            val opener = LocalOpener.current
            TabPill("Now playing", selected = true, onClick = { opener?.opening(NOW_PLAYING_PILL); onNowPlaying() }, modifier = Modifier.returnFocus(NOW_PLAYING_PILL))
            Spacer(Modifier.width(6.dp))
        }
        TabPill(
            "Search", selected = searchSelected, onClick = onSearch, field = true, leading = { ink -> SearchGlyph(ink) },
            modifier = if (tab == null && searchSelected && topFocus != null) Modifier.focusHandle(topFocus) else Modifier,
        )
        Spacer(Modifier.width(10.dp))
        if (profile != null) {
            // Focused, it shows it as the bar's pills and Now Playing's discs do: the white platter, here a ring round the
            // picture (it grows to full size as before, without the lift, whose shadow hardly showed on the bar). At rest
            // nothing changes.
            var avatarFocused by remember { mutableStateOf(false) }
            val ring by androidx.compose.animation.core.animateFloatAsState(
                if (avatarFocused) 1f else 0f, androidx.compose.animation.core.tween(160, easing = com.snacks.player.tv.ui.EaseOut), label = "avatarRing",
            )
            FocusSurface(
                onClick = onProfile, shape = CircleShape, container = Color.Transparent, focusedScale = 1.12f, look = "bar", lift = false,
                modifier = (if (tab == null && !searchSelected && topFocus != null) Modifier.focusHandle(topFocus) else Modifier)
                    .onFocusChanged { avatarFocused = it.isFocused || it.hasFocus }
                    .drawBehind { if (ring > 0f) drawCircle(Palette.Platter.copy(alpha = Palette.Platter.alpha * ring), radius = size.minDimension / 2f + AVATAR_RING.toPx()) }
                    .then(if (profileFocus != null) Modifier.focusHandle(profileFocus) else Modifier).returnFocus(AVATAR_KEY).size(20.dp)
                    // Where it is, for the account menu that hangs from it.
                    .onGloballyPositioned { coordinates ->
                        // Where it sits in the bar, as the bar rests at the top of the screen: the bar slides away (a layer)
                        // as a page scrolls, and the menu opens where the bar comes back to, whenever the avatar was placed.
                        val bar = barPlace[0]
                        val bounds = if (bar != null && bar.isAttached) bar.localBoundingBoxOf(coordinates, false) else coordinates.boundsInRoot()
                        if (AvatarAnchor.bounds.value != bounds) AvatarAnchor.bounds.value = bounds
                    },
            ) {
                Avatar(profile, 20.dp)
            }
        }
    }
}

/** How far the focused avatar's white ring reaches out round its picture. */
private val AVATAR_RING = 2.dp

/** The magnifier of the top bar's search field (stroke icon). */
@Composable
fun SearchGlyph(color: Color) {
    androidx.compose.foundation.Canvas(Modifier.size(10.dp)) {
        val stroke = 1.2.dp.toPx()
        val r = size.minDimension * 0.36f
        drawCircle(color, r, center = androidx.compose.ui.geometry.Offset(r + stroke, r + stroke), style = androidx.compose.ui.graphics.drawscope.Stroke(stroke))
        drawLine(color, androidx.compose.ui.geometry.Offset(r * 1.75f + stroke, r * 1.75f + stroke), androidx.compose.ui.geometry.Offset(size.width, size.height), stroke)
    }
}

/**
 * A top-bar link (a pill, 21.56 px 600): text-2 at rest, the selected tab on a .14 platter, the current one on the white
 * platter under a dark label. The search field rests on e2 with a hairline.
 */
@Composable
fun TabPill(label: String, selected: Boolean, onClick: () -> Unit, field: Boolean = false, leading: (@Composable (Color) -> Unit)? = null, modifier: Modifier = Modifier) {
    val shape = RoundedCornerShape(50)
    var focused by remember { mutableStateOf(false) }
    val context = androidx.compose.ui.platform.LocalContext.current
    val ink = when {
        focused -> Palette.OnPlatter
        selected -> Palette.Text
        else -> Palette.Text2
    }
    val presses = androidx.compose.runtime.remember { androidx.compose.foundation.interaction.MutableInteractionSource() }
    Surface(
        onClick = onClick,
        interactionSource = presses,
        modifier = modifier.surfaceFocus(presses, onClick) {
            if (it.isFocused != focused) com.snacks.player.tv.ui.DebugFocus.mark(context, "tab $label", it.isFocused)
            // Focus in the top bar: the stage's primary button rests (only one thing reads as current).
            if (it.isFocused) FocusLook.current = "bar"
            focused = it.isFocused
        },
        shape = ClickableSurfaceDefaults.shape(shape = shape),
        colors = ClickableSurfaceDefaults.colors(
            containerColor = when {
                selected -> Palette.PlatterSelected
                field -> Palette.PlatterRest
                else -> Color.Transparent
            },
            contentColor = ink,
            focusedContainerColor = Palette.Platter,
            focusedContentColor = Palette.OnPlatter,
            pressedContainerColor = Palette.Platter,
            pressedContentColor = Palette.OnPlatter,
        ),
        scale = ClickableSurfaceDefaults.scale(scale = if (LocalReduceMotion.current) 1f else 0.94f, focusedScale = 1f),
    ) {
        Row(Modifier.height(28.dp.withText()).padding(horizontal = 10.dp), verticalAlignment = Alignment.CenterVertically) {
            if (leading != null) {
                leading(ink)
                Spacer(Modifier.width(6.dp))
            }
            Text(label, style = MaterialTheme.typography.labelLarge, color = ink)
        }
    }
}

/** Where the bar's avatar is on the screen: the account menu hangs from it. */
object AvatarAnchor {
    val bounds = mutableStateOf<androidx.compose.ui.geometry.Rect?>(null)
}

/**
 * The avatar's menu (the desktop's account menu), one of the menus: the profile (its avatar and name) as the caps label,
 * then Switch profile, Settings and Sign out as full-width rows with their icons. It hangs from the avatar, its end on
 * the avatar's end. Back closes it.
 */
@Composable
fun AccountMenu(
    profile: com.snacks.player.tv.api.User?,
    onClose: () -> Unit,
    onSwitch: () -> Unit,
    onSettings: () -> Unit,
    onSignOut: () -> Unit,
    modifier: Modifier = Modifier,
) {
    androidx.activity.compose.BackHandler(onBack = onClose)
    val rows = remember(onSwitch, onSettings, onSignOut) {
        listOf(
            com.snacks.player.tv.ui.MenuEntry("Switch profile", icon = "users", onSelect = onSwitch),
            com.snacks.player.tv.ui.MenuEntry("Settings", icon = "settings", onSelect = onSettings),
            com.snacks.player.tv.ui.MenuEntry("Sign out", icon = "sign-out", onSelect = onSignOut),
        )
    }
    @OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
    Column(
        modifier
            .hangFrom({ AvatarAnchor.bounds.value }, alignEnd = true, fallbackEnd = 40.dp, fallbackTop = 50.dp)
            .testTag("account-menu")
            // As wide as its longest row, between the menus' least and most.
            .widthIn(min = com.snacks.player.tv.ui.menuPanelWidth(120.dp), max = com.snacks.player.tv.ui.menuPanelWidth(320.dp))
            .width(androidx.compose.foundation.layout.IntrinsicSize.Max)
            .menuPanel()
            // Focus stays in the open menu every way the D-pad moves; Back or a choice closes it.
            .focusProperties {
                exit = { direction ->
                    if (direction == androidx.compose.ui.focus.FocusDirection.Up || direction == androidx.compose.ui.focus.FocusDirection.Down ||
                        direction == androidx.compose.ui.focus.FocusDirection.Left || direction == androidx.compose.ui.focus.FocusDirection.Right
                    ) androidx.compose.ui.focus.FocusRequester.Cancel else androidx.compose.ui.focus.FocusRequester.Default
                }
            }
            .focusGroup(),
        verticalArrangement = Arrangement.spacedBy(com.snacks.player.tv.ui.MenuRowGap),
    ) {
        if (profile != null) com.snacks.player.tv.ui.MenuHeader(profile.name) { Avatar(profile, 14.dp) }
        // Each row named as before for the focus checks (the label alone).
        rows.forEachIndexed { index, entry ->
            com.snacks.player.tv.ui.MenuItem(entry, if (index == 0) Modifier.initialFocus(true) else Modifier, label = entry.label)
        }
    }
}


/**
 * The top bar on a page above Home (a title, a person, search, settings): the same bar, its tab chosen by the page.
 * A tab returns to Home on that tab; the avatar opens the account menu here.
 */
@Composable
fun PageTopBar(
    graph: com.snacks.player.tv.AppGraph,
    navigator: com.snacks.player.tv.ui.Navigator,
    tab: Tab?,
    solid: Boolean,
    searchSelected: Boolean = false,
    down: androidx.compose.ui.focus.FocusRequester? = null,
    scrolledAway: Boolean = false,
    topFocus: androidx.compose.ui.focus.FocusRequester? = null,
    onBarFocus: (Boolean) -> Unit = {},
    /** False on Settings: its bar stays exactly as it was (see TopBar). */
    sidewaysGuard: Boolean = true,
) {
    val auth by graph.auth.state.collectAsState()
    val music by graph.music.state.collectAsState()
    var menu by remember { mutableStateOf(false) }
    val avatarFocus = remember { androidx.compose.ui.focus.FocusRequester() }
    val ownPlace = remember { androidx.compose.ui.focus.FocusRequester() }
    // Over a page with a hero the bar never covers content: at the page's top it floats over the picture on a soft
    // scrim; once the page scrolls it slides up out of the way (240 ms, as Home's), and it comes back with the top, or
    // when focus goes up into it.
    var barFocused by remember { mutableStateOf(false) }
    val away by androidx.compose.animation.core.animateFloatAsState(
        if (scrolledAway && !barFocused && !LocalReduceMotion.current) 1f else if (scrolledAway && !barFocused) 1f else 0f,
        androidx.compose.animation.core.tween(240, easing = EaseOut), label = "bar",
    )
    val home: (Tab) -> Unit = { chosen ->
        TabRequests.pending.value = chosen
        while (navigator.canPop) navigator.pop()
    }
    Box(Modifier.fillMaxSize()) {
        Box(
            Modifier.fillMaxWidth()
                .graphicsLayer { translationY = -size.height * away; alpha = 1f - away }
                .onFocusChanged {
                    barFocused = it.hasFocus
                    onBarFocus(it.hasFocus)
                }
                .then(if (!solid) Modifier.background(androidx.compose.ui.graphics.Brush.verticalGradient(0f to Palette.Canvas.copy(alpha = 0.72f), 1f to androidx.compose.ui.graphics.Color.Transparent)) else Modifier),
        ) {
        TopBar(
            tab, home, auth.active, { menu = true }, music.active,
            onSearch = { if (!searchSelected) navigator.push(com.snacks.player.tv.ui.Screen.Search) },
            onSettings = { navigator.push(com.snacks.player.tv.ui.Screen.Settings) },
            onNowPlaying = { navigator.push(com.snacks.player.tv.ui.Screen.NowPlaying) },
            searchSelected = searchSelected,
            solid = solid,
            down = down,
            // The page's own place in the bar (its tab), where Up from the page lands, also when the page names none.
            topFocus = topFocus ?: ownPlace,
            sidewaysGuard = sidewaysGuard,
            profileFocus = avatarFocus,
        )
        }
        if (menu) {
            AccountMenu(
                auth.active,
                // Back: focus to the avatar first (the menu's row leaves with it), then the menu goes.
                onClose = { avatarFocus.requestFocusIfAttached(); menu = false },
                onSwitch = { menu = false; graph.leftScreens.fromAccountMenu = true; graph.auth.leaveProfile() },
                onSettings = { menu = false; navigator.push(com.snacks.player.tv.ui.Screen.Settings) },
                onSignOut = { menu = false; graph.auth.signOut() },
                modifier = Modifier.align(Alignment.TopEnd),
            )
        }
    }
}

/** The page's tab for a title: Movies, TV Shows or Music. */
fun tabFor(type: String?): Tab? = when (type) {
    "movie" -> Tab.Movies
    "show", "season", "episode" -> Tab.Shows
    "album", "artist", "track" -> Tab.Music
    else -> null
}
