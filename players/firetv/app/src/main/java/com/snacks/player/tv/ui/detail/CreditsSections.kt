package com.snacks.player.tv.ui.detail

import com.snacks.player.tv.ui.CutText
import com.snacks.player.tv.ui.debugFocus
import com.snacks.player.tv.ui.returnFocus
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
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.MaterialTheme
import androidx.tv.material3.Text
import coil.compose.AsyncImage
import com.snacks.player.tv.api.Item
import com.snacks.player.tv.data.Artwork
import com.snacks.player.tv.data.Credits
import com.snacks.player.tv.data.Hue
import com.snacks.player.tv.data.PersonCard
import com.snacks.player.tv.ui.FocusGroup
import com.snacks.player.tv.ui.FocusSurface
import com.snacks.player.tv.ui.Palette
import com.snacks.player.tv.ui.PosterCard
import com.snacks.player.tv.ui.SecondSlotRow
import com.snacks.player.tv.ui.rowEntry
import com.snacks.player.tv.ui.rowCard
import androidx.compose.foundation.lazy.itemsIndexed

/** A section heading on a title or person page ("Cast & crew", "More like this", "About"). */
@Composable
fun SectionHeading(text: String, modifier: Modifier = Modifier) {
    Text(
        text,
        modifier = modifier.padding(start = 60.dp, top = 28.dp, bottom = 12.dp),
        style = com.snacks.player.tv.ui.Type.RowHeading,
        color = Palette.Text,
    )
}

/**
 * Cast & crew (the desktop's castRow): round portraits, the initials on the person's own two-tone hue when there is no
 * photo, the name and the role under the circle; selecting one opens the person page.
 */
@Composable
fun CastRow(base: String?, people: List<PersonCard>, onPerson: (PersonCard) -> Unit) {
    if (people.isEmpty()) return
    Column {
        SectionHeading("Cast & crew")
        FocusGroup { group ->
            // Sideways, the current person settles in the second slot (the one before shows, the one before that peeks).
            SecondSlotRow(card = 120.dp, gap = 12.dp) {
            // Up or Down into the row lands on its last current person (else its first): it never jumps sideways.
            val entry = com.snacks.player.tv.ui.rememberRowEntry()
            val rowState = com.snacks.player.tv.ui.rememberNearRowState()
            LazyRow(
                state = rowState,
                modifier = group.then(Modifier.rowEntry(entry, rowState)),
                contentPadding = PaddingValues(horizontal = 60.dp, vertical = 6.dp),
                horizontalArrangement = Arrangement.spacedBy(12.dp),
            ) {
                itemsIndexed(people, key = { _, person -> person.key }) { index, person -> PersonCircle(base, person, onPerson, Modifier.rowCard(entry, index, person.key)) }
            }
            }
        }
    }
}

@Composable
private fun PersonCircle(base: String?, person: PersonCard, onPerson: (PersonCard) -> Unit, modifier: Modifier = Modifier) {
    var focused by remember { mutableStateOf(false) }
    val opener = com.snacks.player.tv.ui.LocalOpener.current
    // Cast circles rest at 218 px and grow to 232 px (detail.css:350-351): laid out at the focused size.
    Column(Modifier.width(120.dp), horizontalAlignment = Alignment.CenterHorizontally) {
        FocusSurface(
            onClick = { opener?.opening("cast:${person.key}"); onPerson(person) },
            shape = CircleShape,
            focusedScale = 1.06f,
            container = Color.Transparent,
            modifier = modifier.size(116.dp).onFocusChanged { focused = it.hasFocus || it.isFocused }.returnFocus("cast:${person.key}").debugFocus { "cast ${person.name}" },
        ) {
            Portrait(base, person.name, person.profile, Modifier.fillMaxSize())
        }
        Spacer(Modifier.height(12.dp))
        CutText(
            person.name,
            style = com.snacks.player.tv.ui.Type.InfoSmall.copy(fontWeight = FontWeight.Medium),
            color = if (focused) Palette.Text else Palette.Text2,
            maxLines = 1,
            textAlign = TextAlign.Center,
        )
        if (person.role.isNotEmpty()) {
            CutText(
                person.role,
                style = com.snacks.player.tv.ui.Type.InfoSmall,
                color = Palette.Text3,
                maxLines = 1,
                textAlign = TextAlign.Center,
            )
        }
    }
}

/** A round portrait, or the initials on the person's own hue (never a blank grey circle). */
@Composable
fun Portrait(base: String?, name: String, profile: String?, modifier: Modifier = Modifier, size: Dp = 109.dp) {
    var failed by remember(profile) { mutableStateOf(false) }
    Box(modifier.clip(CircleShape), contentAlignment = Alignment.Center) {
        // The initials circle (one for people and artists alike), under the photo and in its place when there is none.
        com.snacks.player.tv.ui.InitialsArt(name, Modifier.fillMaxSize(), (size.value * 0.15f).sp, showLetters = profile == null || failed)
        if (profile != null && !failed) {
            AsyncImage(
                model = com.snacks.player.tv.ui.rememberArtRequest(Artwork.url(base, profile, (size.value * 2).toInt())),
                contentDescription = name,
                contentScale = ContentScale.Crop,
                onError = { failed = true },
                modifier = Modifier.fillMaxSize(),
            )
        }
    }
}

/** Whether a title has an About section to show. */
fun hasAbout(item: Item): Boolean =
    Credits.about(item).isNotEmpty() || (item.tagline?.isNotBlank() == true && item.overview != null)

/** The About facts (the desktop's aboutSection): the tagline, then term and value in two columns. */
@Composable
fun AboutSection(item: Item) {
    val rows = remember(item) { Credits.about(item) }
    val tagline = item.tagline?.takeIf { item.overview != null && it.isNotBlank() }
    if (rows.isEmpty() && tagline == null) return
    Column {
        SectionHeading("About")
        Column(Modifier.padding(horizontal = 60.dp).fillMaxWidth(0.7f)) {
            tagline?.let {
                Text(it, style = MaterialTheme.typography.bodyLarge, color = Palette.Text2)
                Spacer(Modifier.height(10.dp))
            }
            rows.forEach { (term, value) ->
                Row(Modifier.padding(vertical = 3.dp)) {
                    Text(term, modifier = Modifier.width(120.dp), style = MaterialTheme.typography.bodyMedium, color = Palette.Text3)
                    Text(value, style = MaterialTheme.typography.bodyMedium, color = Palette.Text)
                }
            }
        }
    }
}

/** "More like this": posters, each opening its title page. */
@Composable
fun RelatedRow(base: String?, items: List<Item>, onOpen: (Item) -> Unit, heading: String = "More like this") {
    if (items.isEmpty()) return
    Column {
        SectionHeading(heading)
        FocusGroup { group ->
        SecondSlotRow(card = 138.dp, gap = 12.dp) {
        // Up or Down into the row lands on its last current title (else its first): it never jumps sideways.
        val entry = com.snacks.player.tv.ui.rememberRowEntry()
        val rowState = com.snacks.player.tv.ui.rememberNearRowState()
        LazyRow(
            state = rowState,
            modifier = group.then(Modifier.rowEntry(entry, rowState)),
            contentPadding = PaddingValues(horizontal = 60.dp, vertical = 8.dp),
            horizontalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            itemsIndexed(items, key = { _, item -> item.id }) { index, item ->
                // Shelf posters rest at 260 px and grow to 277 px.
                Column(Modifier.width(138.dp)) {
                    val opener = com.snacks.player.tv.ui.LocalOpener.current
                    PosterCard(
                        item, base, 138.dp, onClick = { opener?.opening("related:${item.id}"); onOpen(item) }, onFocused = {},
                        modifier = Modifier.rowCard(entry, index, item.id).returnFocus("related:${item.id}").debugFocus { "card ${item.title}" },
                    )
                    Spacer(Modifier.height(14.dp))
                    CutText(item.title, style = MaterialTheme.typography.titleSmall, color = Palette.Text, maxLines = 1)
                    com.snacks.player.tv.data.Catalog.gridSubtitle(item)?.let { CutText(it, style = MaterialTheme.typography.labelMedium, color = Palette.Text3, maxLines = 1) }
                }
            }
        }
        }
        }
    }
}
