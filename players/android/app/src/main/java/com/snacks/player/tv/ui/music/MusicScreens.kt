package com.snacks.player.tv.ui.music

import com.snacks.player.tv.ui.CutText
import com.snacks.player.tv.ui.rowTrailing
import androidx.compose.ui.layout.layout
import com.snacks.player.tv.ui.surfaceFocus
import com.snacks.player.tv.ui.pressGuard
import com.snacks.player.tv.ui.focusHandle
import com.snacks.player.tv.ui.isAttached
import com.snacks.player.tv.ui.orDefault
import androidx.compose.ui.focus.focusProperties
import androidx.compose.foundation.focusGroup
import androidx.compose.ui.platform.testTag
import com.snacks.player.tv.ui.requestFocusIfAttached
import com.snacks.player.tv.ui.keptFocus
import androidx.compose.ui.graphics.Color

import com.snacks.player.tv.ui.buttonRow
import androidx.compose.ui.focus.focusRequester
import com.snacks.player.tv.ui.fadeTopEdge
import androidx.compose.ui.draw.drawBehind
import androidx.compose.runtime.remember
import androidx.compose.runtime.mutableStateOf
import androidx.compose.ui.draw.shadow
import com.snacks.player.tv.ui.debugFocus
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
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.compositeOver
import androidx.compose.ui.draw.clip
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.runtime.setValue
import com.snacks.player.tv.ui.music.visuals.VisualChoice
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.border
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.em
import androidx.tv.material3.LocalContentColor
import androidx.tv.material3.MaterialTheme
import androidx.tv.material3.Text
import coil.compose.AsyncImage
import com.snacks.player.tv.AppGraph
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.data.Artwork
import com.snacks.player.tv.data.Catalog
import com.snacks.player.tv.playback.MusicRules
import com.snacks.player.tv.ui.FallbackArt
import com.snacks.player.tv.ui.FocusSurface
import com.snacks.player.tv.ui.Navigator
import com.snacks.player.tv.ui.Palette
import com.snacks.player.tv.ui.PauseGlyph
import com.snacks.player.tv.ui.PillButton
import com.snacks.player.tv.ui.PlayGlyph
import com.snacks.player.tv.ui.PosterCard
import com.snacks.player.tv.ui.ProgressLine
import com.snacks.player.tv.ui.Screen
import com.snacks.player.tv.ui.SnacksIcon
import com.snacks.player.tv.ui.initialFocus
import com.snacks.player.tv.ui.returnFocus
import com.snacks.player.tv.ui.player.clock
import com.snacks.player.tv.ui.SecondSlotRow
import com.snacks.player.tv.ui.rowEntry
import com.snacks.player.tv.ui.rowCard
import com.snacks.player.tv.ui.withText
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics

/** Now Playing's blurred cover fading away over the visuals, and back over them when they are turned off. */
private const val VISUAL_REVEAL_MS = 700
private const val VISUAL_HIDE_MS = 350

private fun cover(item: Item?): String? = item?.artwork?.poster ?: item?.artwork?.thumb

/** An album: its cover and artist, Play, and the tracks (Select plays from that track). */
@Composable
fun AlbumBody(
    graph: AppGraph,
    navigator: Navigator,
    album: Item,
    list: androidx.compose.foundation.lazy.LazyListState = androidx.compose.foundation.lazy.rememberLazyListState(),
    pageTop: androidx.compose.ui.focus.FocusRequester = androidx.compose.runtime.remember { androidx.compose.ui.focus.FocusRequester() },
) {
    val base = graph.auth.serverBase
    // Back from Now Playing opened from a song: focus goes back to that song (Play stands aside).
    val opener = com.snacks.player.tv.ui.LocalOpener.current
    val returning = com.snacks.player.tv.ui.returningToOpener()
    val play: (Int) -> Unit = play@{ index ->
        val (queue, start) = MusicRules.queue(album.tracks, album.tracks.getOrNull(index)?.id)
        if (queue.isEmpty()) return@play
        graph.music.play(album, queue, start)
        navigator.push(Screen.NowPlaying)
    }
    // The desktop album page (music.css, TV): the 404 px cover, ALBUM in caps, the title at display size, the artist,
    // "2020 · 3 songs · 1m", Play; the track list as content rows that brighten (never inverted) with hairlines.
    BlurredCover(Artwork.url(base, cover(album), 342))
    val scroll = com.snacks.player.tv.ui.rememberPageScroll(list)
    // The page's own scrolling rule: the header (its buttons) shows the page from its top; the songs reveal as a column.
    com.snacks.player.tv.ui.PageList {
    LazyColumn(state = list, contentPadding = PaddingValues(start = 48.dp, end = 48.dp, top = 74.dp, bottom = 160.dp), modifier = Modifier.fillMaxSize().fadeTopEdge(list.canScrollBackward, 44.dp)) {
        item {
            com.snacks.player.tv.ui.PageItem(scroll, 0, first = true) {
            // The text column stands on the cover's foot (music.css:348-354); the cover r 12 px with a deep shadow.
            Row(verticalAlignment = Alignment.Bottom) {
                Box(Modifier.size(202.dp).shadow(22.dp, RoundedCornerShape(6.dp)).clip(RoundedCornerShape(6.dp))) {
                    // (A cover that will not load is as none: the designed card with the album's name.)
                    var coverFailed by remember(cover(album)) { mutableStateOf(false) }
                    FallbackArt(album.title, Modifier.fillMaxSize(), showTitle = cover(album) == null || coverFailed, glyph = "music")
                    AsyncImage(model = Artwork.url(base, cover(album), 500), contentDescription = album.title, contentScale = ContentScale.Crop, onError = { coverFailed = true }, modifier = Modifier.fillMaxSize())
                }
                Spacer(Modifier.width(29.dp))
                Column {
                    Text("ALBUM", style = MaterialTheme.typography.labelMedium.copy(letterSpacing = androidx.compose.ui.unit.TextUnit(0.08f, androidx.compose.ui.unit.TextUnitType.Em)), color = Palette.Text2)
                    Spacer(Modifier.height(4.dp))
                    CutText(album.title, style = com.snacks.player.tv.ui.Type.DisplayTitle, color = Palette.Text, maxLines = 2)
                    (album.artist?.title ?: album.artistName)?.let { Text(it, style = MaterialTheme.typography.titleMedium, color = Palette.Text) }
                    Spacer(Modifier.height(6.dp))
                    val minutes = album.tracks.sumOf { it.durationSeconds ?: 0.0 }.let { (it / 60).toInt() }
                    Text(
                        listOfNotNull(album.year?.toString(), "${album.tracks.size} song${if (album.tracks.size == 1) "" else "s"}", Catalog.runtime(minutes.coerceAtLeast(1))).joinToString("  ·  "),
                        style = MaterialTheme.typography.bodyMedium, color = Palette.Text2,
                    )
                    Spacer(Modifier.height(20.dp))
                    // Album transport, queue actions, and the artist's page.
                    var more by remember { mutableStateOf(false) }
                    // Down from the top bar comes back here, to the button that was current.
                    Row(Modifier.focusHandle(pageTop).buttonRow(), horizontalArrangement = Arrangement.spacedBy(9.dp), verticalAlignment = Alignment.CenterVertically) {
                        PillButton("Play", onClick = { play(0) }, primary = true, large = true, icon = "play", modifier = Modifier.initialFocus(!returning))
                        PillButton("Shuffle", onClick = {
                            val (queue, _) = MusicRules.queue(album.tracks, null)
                            if (queue.isNotEmpty()) {
                                graph.music.play(album, queue.shuffled(), 0)
                                navigator.push(Screen.NowPlaying)
                            }
                        }, large = true, icon = "shuffle")
                        if (album.tracks.any { it.available }) QueueButton(graph.music, album)
                        album.artist?.let { artist ->
                            // Its menu is a window of its own: when it closes (a choice or Back), focus comes back to More,
                            // asked again until it has landed (as the title page's More).
                            val moreButton = remember { androidx.compose.ui.focus.FocusRequester() }
                            val wasMore = remember { booleanArrayOf(false) }
                            val moreFocused = remember { booleanArrayOf(false) }
                            androidx.compose.runtime.LaunchedEffect(more) {
                                if (wasMore[0] && !more) repeat(12) {
                                    kotlinx.coroutines.delay(40)
                                    if (moreFocused[0]) return@LaunchedEffect
                                    moreButton.requestFocusIfAttached()
                                }
                                wasMore[0] = more
                            }
                            Box {
                                PillButton("", onClick = { more = true }, large = true, icon = "more", label = "More", shape = androidx.compose.foundation.shape.CircleShape, modifier = Modifier.focusHandle(moreButton).onFocusChanged { moreFocused[0] = it.isFocused }.returnFocus("album-more"))
                                if (more) {
                                    com.snacks.player.tv.ui.MenuPopover(
                                        label = album.title,
                                        entries = listOf(com.snacks.player.tv.ui.MenuEntry("Go to ${artist.title}", icon = "user") { opener?.opening("album-more"); navigator.push(Screen.Detail(artist.id)) }),
                                        onDismiss = { more = false },
                                    )
                                }
                            }
                        }
                    }
                }
            }
            }
            Spacer(Modifier.height(24.dp))
        }
        itemsIndexed(album.tracks, key = { _, track -> track.id }) { index, track ->
            com.snacks.player.tv.ui.PageItem(scroll, index + 1, kind = com.snacks.player.tv.ui.PageScrollPolicy.Kind.Row, tag = "album-tracks") {
            val actions = remember(track.id) { QueueAnchor() }
            FocusSurface(
                onClick = { opener?.opening("track:${track.id}"); play(index) },
                onLongClick = actions::show,
                modifier = Modifier.fillMaxWidth().padding(vertical = 1.dp).returnFocus("track:${track.id}").then(actions.modifier),
                focusedScale = 1f,
                container = androidx.compose.ui.graphics.Color.Transparent,
                // The current song brightens on a soft platter; its text stays light (no white box).
                focusedContainer = Palette.RowCurrent,
                focusedContent = Palette.Text,
                shape = RoundedCornerShape(10.dp),
            ) {
                // Hairline dividers between the songs, from the title column on (music.css:187-200).
                Row(
                    Modifier.fillMaxWidth().height(40.dp.withText()).drawBehind {
                        if (index > 0) drawLine(Palette.Hairline, androidx.compose.ui.geometry.Offset(54.dp.toPx(), 0f), androidx.compose.ui.geometry.Offset(size.width, 0f), 0.5.dp.toPx())
                    }.padding(horizontal = 16.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Text((track.index ?: (index + 1)).toString(), Modifier.width(22.dp), style = MaterialTheme.typography.bodyMedium, color = Palette.Text2)
                    CutText(track.title, Modifier.weight(1f), style = MaterialTheme.typography.bodyLarge, color = Palette.Text, maxLines = 1)
                    if (actions.focused) QueueHint()
                    actions.Popup(graph.music, track, source = album)
                    // (The title takes what is left after the time and the row's gap: the two never touch.)
                    track.durationSeconds?.let {
                        Spacer(Modifier.width(com.snacks.player.tv.ui.ROW_TRAILING_GAP))
                        Text(clock((it * 1000).toLong()), Modifier.rowTrailing(), style = MaterialTheme.typography.bodyMedium, color = Palette.Text2)
                    }
                }
            }
            }
        }
    }
    }
}

/** An artist: their albums (and the ones they appear on). */
@Composable
fun ArtistBody(
    graph: AppGraph,
    navigator: Navigator,
    artist: Item,
    list: androidx.compose.foundation.lazy.LazyListState = androidx.compose.foundation.lazy.rememberLazyListState(),
    pageTop: androidx.compose.ui.focus.FocusRequester = androidx.compose.runtime.remember { androidx.compose.ui.focus.FocusRequester() },
) {
    val base = graph.auth.serverBase
    // Back from an album this page opened: focus goes back to its card (Play stands aside).
    val opener = com.snacks.player.tv.ui.LocalOpener.current
    val returning = com.snacks.player.tv.ui.returningToOpener()
    val covers = (artist.albums + artist.appearsOn).mapNotNull { cover(it) }
    val portrait = artist.artwork.poster ?: artist.artwork.thumb
    val playTop: (Int, Boolean) -> Unit = { index, shuffle ->
        val tracks = artist.topTracks
        if (tracks.isNotEmpty()) {
            val (queue, start) = MusicRules.queue(tracks, tracks.getOrNull(index)?.id)
            if (queue.isNotEmpty()) {
                if (shuffle) graph.music.play(null, queue.shuffled(), 0, from = artist) else graph.music.play(null, queue, start, from = artist)
                navigator.push(Screen.NowPlaying)
            }
        }
    }
    // The desktop artist page (artist.js:48-88, music.css:311-399): the portrait (or a 2 × 2 mosaic of the albums) over a
    // blurred, tinted copy; ARTIST in caps, the name at display size, "2 albums · genres"; Play and Shuffle; Top songs.
    BlurredCover(Artwork.url(base, portrait ?: covers.firstOrNull(), 342))
    val scroll = com.snacks.player.tv.ui.rememberPageScroll(list)
    com.snacks.player.tv.ui.PageList {
    LazyColumn(state = list, contentPadding = PaddingValues(top = 74.dp, bottom = 160.dp), modifier = Modifier.fillMaxSize().fadeTopEdge(list.canScrollBackward, 44.dp)) {
        var at = 0
        val headerAt = at++
        item {
            com.snacks.player.tv.ui.PageItem(scroll, headerAt, first = true) {
            Column {
            Row(Modifier.padding(horizontal = 48.dp), verticalAlignment = Alignment.Bottom) {
                Box(Modifier.size(150.dp).shadow(22.dp, androidx.compose.foundation.shape.CircleShape).clip(androidx.compose.foundation.shape.CircleShape).background(Palette.Surface3)) {
                    // (A picture that will not load is as none: the initials; a cover of the four that will not, the circle
                    // with the first cover, else the initials.)
                    val picture = portrait ?: covers.firstOrNull()
                    var pictureFailed by remember(picture) { mutableStateOf(false) }
                    var mosaicFailed by remember(covers) { mutableStateOf(false) }
                    if (portrait != null || covers.size < 4 || mosaicFailed) {
                        // Under the picture (and in its place when there is none): the artist's initials circle, as a person's.
                        com.snacks.player.tv.ui.InitialsArt(artist.title, Modifier.fillMaxSize(), com.snacks.player.tv.ui.INITIALS_TITLE_LG, showLetters = picture == null || pictureFailed)
                        AsyncImage(model = Artwork.url(base, picture, 342), contentDescription = artist.title, contentScale = ContentScale.Crop, onError = { pictureFailed = true }, modifier = Modifier.fillMaxSize())
                    } else {
                        Column(Modifier.fillMaxSize()) {
                            covers.take(4).chunked(2).forEach { pair ->
                                Row(Modifier.weight(1f)) {
                                    pair.forEach { art -> AsyncImage(model = Artwork.url(base, art, 185), contentDescription = null, contentScale = ContentScale.Crop, onError = { mosaicFailed = true }, modifier = Modifier.weight(1f).fillMaxSize()) }
                                }
                            }
                        }
                    }
                }
                Spacer(Modifier.width(29.dp))
                Column {
                    Text("ARTIST", style = MaterialTheme.typography.labelMedium.copy(letterSpacing = 0.06.em, fontWeight = FontWeight.Bold), color = Palette.Text2)
                    Spacer(Modifier.height(4.dp))
                    CutText(artist.title, style = com.snacks.player.tv.ui.Type.DisplayTitle, color = Palette.Text, maxLines = 2)
                    val count = artist.albums.size
                    val meta = listOfNotNull("$count album${if (count == 1) "" else "s"}".takeIf { count > 0 }, artist.genres.take(3).joinToString(", ").ifBlank { null })
                    if (meta.isNotEmpty()) Text(meta.joinToString(" · "), style = MaterialTheme.typography.bodyMedium, color = Palette.Text2)
                    if (artist.topTracks.isNotEmpty()) {
                        Spacer(Modifier.height(18.dp))
                        Row(Modifier.focusHandle(pageTop).buttonRow(), horizontalArrangement = Arrangement.spacedBy(9.dp)) {
                            PillButton("Play", onClick = { playTop(0, false) }, primary = true, large = true, icon = "play", modifier = Modifier.initialFocus(!returning))
                            PillButton("Shuffle", onClick = { playTop(0, true) }, large = true, icon = "shuffle")
                            if (artist.topTracks.any { it.available }) QueueButton(graph.music, artist)
                        }
                    }
                }
            }
            Spacer(Modifier.height(24.dp))
            }
            }
        }
        if (artist.topTracks.isNotEmpty()) {
            at++
            item { Text("Top songs", Modifier.padding(start = 48.dp, bottom = 6.dp), style = com.snacks.player.tv.ui.Type.RowHeading, color = Palette.Text) }
            val songsFrom = at
            at += artist.topTracks.take(5).size
            itemsIndexed(artist.topTracks.take(5), key = { _, track -> "top:${track.id}" }) { index, track ->
                com.snacks.player.tv.ui.PageItem(scroll, songsFrom + index, first = artist.topTracks.isEmpty(), kind = com.snacks.player.tv.ui.PageScrollPolicy.Kind.Row) {
                val actions = remember(track.id) { QueueAnchor() }
                FocusSurface(
                    onClick = { opener?.opening("song:${track.id}"); playTop(index, false) },
                    onLongClick = actions::show,
                    modifier = Modifier.padding(horizontal = 48.dp).fillMaxWidth().padding(vertical = 1.dp).returnFocus("song:${track.id}").debugFocus { "song ${track.title}" }.then(actions.modifier),
                    focusedScale = 1f,
                    container = androidx.compose.ui.graphics.Color.Transparent,
                    focusedContainer = Palette.RowCurrent,
                    focusedContent = Palette.Text,
                    shape = RoundedCornerShape(10.dp),
                ) {
                    Row(
                        Modifier.fillMaxWidth().height(40.dp.withText()).drawBehind {
                            if (index > 0) drawLine(Palette.Hairline, androidx.compose.ui.geometry.Offset(54.dp.toPx(), 0f), androidx.compose.ui.geometry.Offset(size.width, 0f), 0.5.dp.toPx())
                        }.padding(horizontal = 16.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Text("${index + 1}", Modifier.width(22.dp), style = MaterialTheme.typography.bodyMedium, color = Palette.Text2)
                        CutText(track.title, Modifier.weight(1f), style = MaterialTheme.typography.bodyLarge, color = Palette.Text, maxLines = 1)
                        if (actions.focused) QueueHint()
                        actions.Popup(graph.music, track, source = artist)
                        // (The title takes what is left after the album, the time and the row's gaps: none of them touch.)
                        track.album?.title?.let {
                            Spacer(Modifier.width(com.snacks.player.tv.ui.ROW_TRAILING_GAP))
                            CutText(it, Modifier.width(180.dp).rowTrailing(), style = MaterialTheme.typography.bodyMedium, color = Palette.Text2, maxLines = 1)
                        }
                        track.durationSeconds?.let {
                            Spacer(Modifier.width(com.snacks.player.tv.ui.ROW_TRAILING_GAP))
                            Text(clock((it * 1000).toLong()), Modifier.rowTrailing(), style = MaterialTheme.typography.bodyMedium, color = Palette.Text2)
                        }
                    }
                }
                }
            }
            at++
            item { Spacer(Modifier.height(18.dp)) }
        }
        listOf("Albums" to artist.albums, "Appears on" to artist.appearsOn).filter { it.second.isNotEmpty() }.forEachIndexed { row, (title, albums) ->
            val shelfAt = at++
            item {
                com.snacks.player.tv.ui.PageItem(scroll, shelfAt, first = artist.topTracks.isEmpty() && row == 0) {
                Column {
                Text(title, Modifier.padding(start = 48.dp, top = 8.dp), style = com.snacks.player.tv.ui.Type.RowHeading, color = Palette.Text)
                SecondSlotRow(card = 150.dp, gap = 14.dp, gutter = 48.dp) {
                // Up or Down into the row lands on its last current album (else its first): it never jumps sideways.
                val entry = com.snacks.player.tv.ui.rememberRowEntry()
                val rowState = com.snacks.player.tv.ui.rememberNearRowState()
                LazyRow(state = rowState, modifier = Modifier.rowEntry(entry, rowState), contentPadding = PaddingValues(horizontal = 48.dp, vertical = 12.dp), horizontalArrangement = Arrangement.spacedBy(14.dp)) {
                    itemsIndexed(albums, key = { _, album -> album.id }) { index, album ->
                        Column(Modifier.width(150.dp)) {
                            PosterCard(album, base, 150.dp, onClick = { opener?.opening("album:${album.id}"); navigator.push(Screen.Detail(album.id)) }, onFocused = {},
                                modifier = Modifier.rowCard(entry, index, album.id).initialFocus(artist.topTracks.isEmpty() && row == 0 && index == 0 && !returning).returnFocus("album:${album.id}").debugFocus { "card ${album.title}" })
                            Spacer(Modifier.height(8.dp))
                            CutText(album.title, style = MaterialTheme.typography.titleSmall, color = Palette.Text, maxLines = 1)
                            album.year?.let { Text(it.toString(), style = MaterialTheme.typography.labelMedium, color = Palette.Text3) }
                        }
                    }
                }
                }
                }
                }
            }
        }
    }
    }
}

@Composable
private fun QueueHint() {
    Row(Modifier.padding(start = 12.dp).rowTrailing(), verticalAlignment = Alignment.CenterVertically) {
        SnacksIcon("queue", Palette.Accent, 13.dp)
        Text("Hold OK to queue", Modifier.padding(start = 5.dp), style = MaterialTheme.typography.labelMedium, color = Palette.Text2)
    }
}

/** The current track, its cover, the queue in play order, and the transport. */
@Composable
fun NowPlayingScreen(graph: AppGraph, navigator: Navigator) {
    val state by graph.music.state.collectAsState()
    val base = graph.auth.serverBase
    val track = state.current
    if (track == null) {
        Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
            Text("Nothing is playing.", style = MaterialTheme.typography.bodyLarge, color = Palette.Text2)
        }
        return
    }
    // The desktop's Now Playing (music.css, TV): PLAYING FROM at the top, the 538 px cover on the left, NOW PLAYING with the
    // title at display size, the artist and album, the white timeline with its times, the controls with the white
    // play/pause disc in the middle, and the queue panel (e3, r 20 px) on the right with Now playing and Up next.
    Box(Modifier.fillMaxSize()) {
        // The song's own album: the album played, else the one the song is on (an artist's songs come from several).
        val albumArt = cover(state.album) ?: MusicRules.albumCover(track)
        val albumTitle = state.album?.title ?: track.album?.title ?: track.parent?.title
        // The visualizer (this TV's pick, Fluid at first) under the blurred cover, which fades away once the visuals have
        // drawn (they fade with the screen as it comes and goes), and back over them when they are turned off.
        val device by graph.settings.collectAsState()
        val context = androidx.compose.ui.platform.LocalContext.current
        val supported = remember { com.snacks.player.tv.ui.music.visuals.visualsSupported(context) }
        var visualFailed by remember { mutableStateOf(false) }
        var visualDrawn by remember { mutableStateOf(false) }
        val wants = supported && !visualFailed && VisualChoice.shows(device.musicVisual)
        var visualStyle by remember { mutableStateOf(device.musicVisual) }
        if (VisualChoice.shows(device.musicVisual)) visualStyle = device.musicVisual
        val coverAlpha = remember { androidx.compose.animation.core.Animatable(1f) }
        val reveal = wants && visualDrawn
        androidx.compose.runtime.LaunchedEffect(reveal, wants, visualFailed) {
            when {
                visualFailed -> coverAlpha.snapTo(1f)
                reveal -> coverAlpha.animateTo(0f, androidx.compose.animation.core.tween(VISUAL_REVEAL_MS))
                !wants -> coverAlpha.animateTo(1f, androidx.compose.animation.core.tween(VISUAL_HIDE_MS))
            }
        }
        // Off: the cover comes back over the visuals first; then they go.
        val fading by remember { androidx.compose.runtime.derivedStateOf { coverAlpha.value < 1f } }
        val drawing = wants || (supported && !visualFailed && fading)
        androidx.compose.runtime.LaunchedEffect(drawing) { if (!drawing) visualDrawn = false }
        BlurredCover(
            Artwork.url(base, albumArt, 342), saturation = 1.7f, imageAlpha = { coverAlpha.value },
            underneath = if (!drawing) null else {
                {
                    com.snacks.player.tv.ui.music.visuals.MusicVisuals(
                        tap = graph.music.tap,
                        style = visualStyle,
                        coverUrl = Artwork.url(base, albumArt, 500),
                        colors = track.artwork.colors ?: track.parent?.artwork?.colors,
                        onDrawn = { visualDrawn = true },
                        onFailure = { visualFailed = true },
                        modifier = Modifier.fillMaxSize(),
                    )
                }
            },
        )
        // "Playing from" what it was started from, as the desktop names it: the album, or the artist (nothing with neither).
        (state.from ?: state.album)?.title?.takeIf { it.isNotBlank() }?.let { from ->
            Column(Modifier.align(Alignment.TopCenter).padding(top = 18.dp), horizontalAlignment = Alignment.CenterHorizontally) {
                Text("PLAYING FROM", style = MaterialTheme.typography.labelMedium.copy(letterSpacing = 0.08.em), color = Palette.Text2)
                Text(from, style = MaterialTheme.typography.bodyMedium.copy(fontWeight = FontWeight.SemiBold), color = Palette.Text)
            }
        }
        // The queue's playing row and first row (Right from Repeat goes in there).
        val playingRow = remember { androidx.compose.ui.focus.FocusRequester() }
        val firstRow = remember { androidx.compose.ui.focus.FocusRequester() }
        // The Visualizer button (the desktop's), the transport row's last control: the style under the controls, remembered
        // on this TV; its menu lists the styles, then Off.
        var visualMenu by remember { mutableStateOf(false) }
        val visualEntries = com.snacks.player.tv.data.SettingsOptions.MUSIC_VISUAL.map { choice ->
            com.snacks.player.tv.ui.MenuEntry(choice.label, checked = choice.value == device.musicVisual) {
                visualMenu = false
                graph.updateSettings { it.copy(musicVisual = choice.value) }
            }
        }

        Row(Modifier.fillMaxSize().padding(start = 48.dp, end = 48.dp, top = 52.dp, bottom = 17.dp), verticalAlignment = Alignment.CenterVertically) {
            Box(Modifier.size(269.dp).clip(RoundedCornerShape(5.dp)).background(Palette.Surface3)) {
                val playingCover = albumArt
                var playingFailed by remember(playingCover) { mutableStateOf(false) }
                FallbackArt(albumTitle ?: track.title, Modifier.fillMaxSize(), showTitle = playingCover == null || playingFailed, glyph = "music")
                AsyncImage(model = Artwork.url(base, playingCover, 780), contentDescription = null, contentScale = ContentScale.Crop, onError = { playingFailed = true }, modifier = Modifier.fillMaxSize())
            }
            Spacer(Modifier.width(43.dp))
            Column(Modifier.width(283.dp)) {
                // A title on two lines grows the block upward: the column is laid out as if it had one (its second line
                // drawn above), so the controls below never move when the title wraps. One line: as it always was.
                val secondLine = remember { intArrayOf(0) }
                val measurer = androidx.compose.ui.text.rememberTextMeasurer()
                val oneLine = remember(measurer) { measurer.measure("Ag", style = com.snacks.player.tv.ui.Type.Display, maxLines = 1).size.height }
                Column(
                    Modifier.layout { measurable, constraints ->
                        val placeable = measurable.measure(constraints)
                        val height = (placeable.height - secondLine[0]).coerceAtLeast(0)
                        layout(placeable.width, height) { placeable.place(0, -secondLine[0]) }
                    },
                ) {
                    Text("NOW PLAYING", style = MaterialTheme.typography.labelMedium.copy(letterSpacing = 0.08.em), color = Palette.Text2)
                    Spacer(Modifier.height(8.dp))
                    CutText(
                        track.title, style = com.snacks.player.tv.ui.Type.DisplayTitle, color = Palette.Text, maxLines = 2, onTextLayout = { layout -> secondLine[0] = if (layout.lineCount > 1) (layout.size.height - oneLine).coerceAtLeast(0) else 0 },
                    )
                }
                CutText(
                    listOfNotNull(track.artistName ?: track.artist?.title ?: track.grandparent?.title ?: state.album?.artist?.title ?: state.album?.artistName, albumTitle).joinToString("  ·  "),
                    style = MaterialTheme.typography.titleMedium.copy(fontWeight = FontWeight.Medium), color = Palette.Text2, maxLines = 1,
                )
                Spacer(Modifier.height(24.dp))
                val fraction = if (state.durationMs > 0) state.positionMs.toFloat() / state.durationMs else 0f
                ProgressLine(fraction, Modifier.fillMaxWidth(), height = 2.dp, fill = Palette.Text)
                Row(Modifier.fillMaxWidth().padding(top = 8.dp)) {
                    Text(clock(state.positionMs), style = MaterialTheme.typography.bodyMedium, color = Palette.Text2)
                    Spacer(Modifier.weight(1f))
                    Text("-" + clock((state.durationMs - state.positionMs).coerceAtLeast(0)), style = MaterialTheme.typography.bodyMedium, color = Palette.Text2)
                }
                Spacer(Modifier.height(16.dp))
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceEvenly, verticalAlignment = Alignment.CenterVertically) {
                    // Shuffle and repeat flank the transport, as on the desktop; on, they take the accent (toggles): on the white disc
                    // of focus the deep accent, as the title page's My List and Watched (their on state seen with focus on them too).
                    RoundControl(size = 34.dp, onClick = graph.music::toggleShuffle) { ink ->
                        Text("\u21C4", style = MaterialTheme.typography.titleMedium, color = if (!state.shuffle) ink else if (ink == Palette.Text) Palette.Accent else Palette.AccentDeep)
                    }
                    RoundControl(size = 34.dp, onClick = graph.music::previous) { ink -> SkipGlyph(ink, forward = false) }
                    RoundControl(size = 50.dp, onClick = graph.music::toggle, modifier = Modifier.initialFocus(true)) { ink ->
                        if (state.playing) PauseGlyph(ink, size = 16.dp) else PlayGlyph(ink, size = 17.dp)
                    }
                    RoundControl(size = 34.dp, onClick = graph.music::next) { ink -> SkipGlyph(ink, forward = true) }
                    // Right from the row's last control goes into the queue at the playing track (else its first), not the row
                    // level with it.
                    val intoQueue = Modifier.focusProperties { right = if (playingRow.isAttached) playingRow else firstRow.orDefault() }
                    RoundControl(size = 34.dp, onClick = graph.music::cycleRepeat) { ink ->
                        val on = state.repeat != androidx.media3.common.Player.REPEAT_MODE_OFF
                        Text(if (state.repeat == androidx.media3.common.Player.REPEAT_MODE_ONE) "\u21BB1" else "\u21BB", style = MaterialTheme.typography.titleMedium, color = if (!on) ink else if (ink == Palette.Text) Palette.Accent else Palette.AccentDeep)
                    }
                    Box {
                        RoundControl(size = 34.dp, onClick = { visualMenu = true }, modifier = intoQueue.testTag("visualizer").semantics { contentDescription = "Visualizer" }) { ink ->
                            com.snacks.player.tv.ui.SnacksIcon("sparkles", ink, 18.dp)
                        }
                        if (visualMenu) com.snacks.player.tv.ui.MenuPopover(label = "Visualizer", entries = visualEntries, onDismiss = { visualMenu = false }, above = true, alignEnd = true)
                    }
                }
                state.error?.let { Text(it, Modifier.padding(top = 10.dp), style = MaterialTheme.typography.labelMedium, color = Palette.Danger) }
            }
            Spacer(Modifier.weight(1f))
            Column(
                // The menus' panel: 14 dp corners and the hairline (it stands on the page: no shadow).
                Modifier.width(220.dp).fillMaxHeight().clip(RoundedCornerShape(14.dp)).background(Palette.Surface3)
                    .border(0.5.dp, Palette.Hairline, RoundedCornerShape(14.dp)).padding(horizontal = 8.dp, vertical = 16.dp),
            ) {
                // Down on the queue's last row stays on it (as Up on its first and the far edge sideways do): it never drops to
                // the controls below and to the left of the queue.
                val playingPosition = remember(state.order, state.index) { state.order.indexOf(state.index).coerceAtLeast(0) }
                val queueScroll = androidx.compose.foundation.lazy.rememberLazyListState(playingPosition)
                var browsing by remember { mutableStateOf(false) }
                androidx.compose.runtime.LaunchedEffect(playingPosition) {
                    if (!browsing) queueScroll.scrollToItem(playingPosition)
                }
                @OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)
                LazyColumn(
                    Modifier.testTag("now-playing-queue").onFocusChanged { browsing = it.hasFocus }
                        .focusProperties {
                            exit = { direction ->
                                if (direction == androidx.compose.ui.focus.FocusDirection.Down) androidx.compose.ui.focus.FocusRequester.Cancel
                                else androidx.compose.ui.focus.FocusRequester.Default
                            }
                        }
                        .focusGroup(),
                    state = queueScroll,
                ) {
                    itemsIndexed(state.order, key = { _, index -> state.entries[index].key }) { position, index ->
                        val entry = state.entries[index]
                        val item = entry.track
                        val current = index == state.index
                        val place = (if (current) Modifier.focusHandle(playingRow) else Modifier).then(if (position == 0) Modifier.focusHandle(firstRow) else Modifier)
                        if (current || position == playingPosition + 1) {
                            val heading = if (current) "NOW PLAYING" else "UP NEXT"
                            // The menus' caps label.
                            Text(heading, Modifier.padding(start = 6.dp, top = if (current) 0.dp else 12.dp, bottom = 6.dp), style = com.snacks.player.tv.ui.MenuHeaderTextStyle, color = Palette.Text3)
                        }
                        FocusSurface(
                            onClick = { graph.music.skipTo(index) },
                            modifier = Modifier.fillMaxWidth().then(place).padding(vertical = 1.dp),
                            focusedScale = 1f,
                            // Focused, it lifts on its soft layered shadow (the focus language of cards); at rest nothing changes.
                            // The platter and the lift are focus's alone: the playing row is marked by its cover's bars.
                            restScale = 1f,
                            look = "row",
                            container = androidx.compose.ui.graphics.Color.Transparent,
                            // The focused row: the app's focused-row platter (as an episode's), above the playing row's; opaque
                            // (that platter over the queue's panel), so its lifted shadow never shows through it.
                            focusedContainer = Palette.RowCurrent.compositeOver(Palette.Surface3),
                            shape = RoundedCornerShape(6.dp),
                        ) {
                            Row(Modifier.fillMaxWidth().padding(6.dp), verticalAlignment = Alignment.CenterVertically) {
                                Box(Modifier.size(32.dp).clip(RoundedCornerShape(3.dp)).background(Palette.Surface4)) {
                                    // The album's cover, else the track's own or its album's; with none, the cards' own art under it.
                                    val art = cover(entry.album) ?: MusicRules.albumCover(item) ?: com.snacks.player.tv.ui.posterPath(item)
                                    com.snacks.player.tv.ui.FallbackArt(entry.album?.title ?: item.album?.title ?: item.parent?.title ?: item.title, Modifier.fillMaxSize(), showTitle = false, glyph = "music")
                                    AsyncImage(model = Artwork.url(base, art, 92), contentDescription = null, contentScale = ContentScale.Crop, modifier = Modifier.fillMaxSize())
                                    if (current) PlayingBars(state.playing, Modifier.fillMaxSize())
                                }
                                Spacer(Modifier.width(8.dp))
                                Column(Modifier.weight(1f)) {
                                    CutText(item.title, style = MaterialTheme.typography.bodyMedium.copy(fontWeight = FontWeight.SemiBold), color = Palette.Text, maxLines = 1)
                                    (item.artistName ?: item.artist?.title ?: item.grandparent?.title ?: entry.album?.artist?.title ?: entry.album?.artistName)?.let { CutText(it, style = MaterialTheme.typography.labelMedium, color = Palette.Text2, maxLines = 1) }
                                }
                                // (The title takes what is left after the time and the row's gap: the two never touch.)
                                item.durationSeconds?.let {
                                    Spacer(Modifier.width(com.snacks.player.tv.ui.ROW_TRAILING_GAP))
                                    Text(clock((it * 1000).toLong()), Modifier.rowTrailing(), style = MaterialTheme.typography.labelMedium, color = Palette.Text2)
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}

/**
 * The playing track's mark on its cover in the queue (the desktop's, queue-panel.js `equalizer('queue-eq')`, music.css
 * .eq and .queue-eq): four white bars, 3 px apart, on a half-dark scrim over the cover, inset 30 % and 26 %, each bouncing
 * on its own beat (0.9, 0.7, 1.05 and 0.8 s, there and back) while it plays and holding still while it is paused; with
 * Reduce motion, still at their resting heights. Drawn only (the beat is read as it is drawn): nothing recomposes.
 */
@Composable
private fun PlayingBars(playing: Boolean, modifier: Modifier = Modifier) {
    val reduce = com.snacks.player.tv.ui.LocalReduceMotion.current
    val beat = androidx.compose.runtime.remember { androidx.compose.runtime.mutableLongStateOf(0L) }
    androidx.compose.runtime.LaunchedEffect(playing, reduce) {
        if (!playing || reduce) return@LaunchedEffect
        val from = beat.longValue
        val start = androidx.compose.runtime.withFrameMillis { it }
        while (true) androidx.compose.runtime.withFrameMillis { now -> beat.longValue = from + (now - start) }
    }
    androidx.compose.foundation.Canvas(modifier.background(PLAYING_SCRIM).testTag("playing-bars")) {
        val left = size.width * 0.26f
        val top = size.width * 0.30f
        val room = size.width - 2 * left
        val tall = size.height - 2 * top
        val gap = 1.5.dp.toPx()
        val bar = (room - 3 * gap) / 4
        val corner = androidx.compose.ui.geometry.CornerRadius(0.5.dp.toPx())
        for (index in 0 until 4) {
            val height = tall * (if (reduce) BAR_STILL[index] else barHeight(index, beat.longValue))
            drawRoundRect(
                androidx.compose.ui.graphics.Color.White,
                topLeft = androidx.compose.ui.geometry.Offset(left + index * (bar + gap), top + tall - height),
                size = androidx.compose.ui.geometry.Size(bar, height),
                cornerRadius = corner,
            )
        }
    }
}

/** The playing bars' scrim (music.css .queue-eq: rgb(7 8 12 / 0.5)). */
private val PLAYING_SCRIM = androidx.compose.ui.graphics.Color(0x8007080C)

/** Each bar's beat (ms) and how far into it it starts (the desktop's negative delays). */
private val BAR_BEATS = longArrayOf(900L, 700L, 1050L, 800L)
private val BAR_AHEAD = longArrayOf(0L, 350L, 600L, 200L)

/** The bars' heights with Reduce motion (music.css: html[data-motion="reduced"] .eq i). */
private val BAR_STILL = floatArrayOf(0.45f, 0.85f, 0.6f, 0.75f)

/** The desktop's --ease-in-out. */
private val BarEase = androidx.compose.animation.core.CubicBezierEasing(0.65f, 0f, 0.35f, 1f)

/** Bar [index]'s height (a share of its room) [ms] into the playing: eq-bounce, 0.25 to 0.95 at 45 %, to 0.45, there and back. */
private fun barHeight(index: Int, ms: Long): Float {
    val beat = BAR_BEATS[index]
    val into = ms + BAR_AHEAD[index]
    val forward = (into / beat) % 2 == 0L
    val at = (into % beat).toFloat() / beat
    val along = if (forward) at else 1f - at
    return if (along <= 0.45f) 0.25f + 0.70f * BarEase.transform(along / 0.45f)
    else 0.95f - 0.50f * BarEase.transform((along - 0.45f) / 0.55f)
}

/** A round control (player buttons): a translucent disc at rest, the white platter under a dark glyph when current. */
@Composable
private fun RoundControl(size: androidx.compose.ui.unit.Dp, onClick: () -> Unit, modifier: Modifier = Modifier, glyph: @Composable (androidx.compose.ui.graphics.Color) -> Unit) {
    var focused by androidx.compose.runtime.remember { androidx.compose.runtime.mutableStateOf(false) }
    val presses = androidx.compose.runtime.remember { androidx.compose.foundation.interaction.MutableInteractionSource() }
    androidx.tv.material3.Surface(
        onClick = onClick,
        interactionSource = presses,
        modifier = modifier.size(size).surfaceFocus(presses, onClick) { focused = it.isFocused },
        shape = androidx.tv.material3.ClickableSurfaceDefaults.shape(shape = androidx.compose.foundation.shape.CircleShape),
        colors = androidx.tv.material3.ClickableSurfaceDefaults.colors(
            containerColor = androidx.compose.ui.graphics.Color.Transparent,
            focusedContainerColor = Palette.Platter,
            pressedContainerColor = Palette.Platter,
        ),
        scale = androidx.tv.material3.ClickableSurfaceDefaults.scale(scale = 0.94f, focusedScale = 1f),
    ) {
        Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { glyph(if (focused) Palette.OnPlatter else Palette.Text) }
    }
}

/** Previous / next: a bar and a triangle. */
@Composable
private fun SkipGlyph(color: androidx.compose.ui.graphics.Color, forward: Boolean) {
    androidx.compose.foundation.Canvas(Modifier.size(13.dp)) {
        val w = size.width
        val h = size.height
        val bar = w * 0.16f
        val path = androidx.compose.ui.graphics.Path().apply {
            if (forward) { moveTo(0f, 0f); lineTo(w - bar, h / 2); lineTo(0f, h) } else { moveTo(w, 0f); lineTo(bar, h / 2); lineTo(w, h) }
            close()
        }
        drawPath(path, color)
        drawRect(color, topLeft = androidx.compose.ui.geometry.Offset(if (forward) w - bar else 0f, 0f), size = androidx.compose.ui.geometry.Size(bar, h))
    }
}
