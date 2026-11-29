package com.snacks.player.tv

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.width
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.semantics.SemanticsNode
import androidx.compose.ui.semantics.SemanticsProperties
import androidx.compose.ui.semantics.getOrNull
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.text.TextLayoutResult
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.snacks.player.tv.ui.CutFrom
import com.snacks.player.tv.ui.CutText
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

/**
 * Words cut to their place (CutText): at every width, on one line and on two, left and centred, the words that fit and
 * one "…" with nothing loose before it (a space, a stop, a comma, a dash), the line whole inside its box; words that fit
 * stay whole; a menu's column sized to its widest label (intrinsic sizes) sees the whole words.
 */
@RunWith(RobolectricTestRunner::class)
@Config(qualifiers = "w960dp-h540dp-xhdpi")
class CutTextTest {
    @get:Rule
    val compose = createComposeRule()

    private val words = "The Extraordinarily Long Name. Then, at last — the war; and after it, peace."
    private val widths = (24..220 step 3).toList()
    private val style = TextStyle(fontSize = 12.sp)

    private fun node(tag: String): SemanticsNode = compose.onNodeWithTag(tag, useUnmergedTree = true).fetchSemanticsNode()

    private fun shown(node: SemanticsNode): String = node.config[SemanticsProperties.Text].joinToString { it.text }

    private fun layoutOf(node: SemanticsNode): TextLayoutResult {
        val layouts = ArrayList<TextLayoutResult>()
        node.config[SemanticsActions.GetTextLayoutResult].action?.invoke(layouts)
        return layouts.first()
    }

    /** What is wrong with the cut at [tag] in a box [width] dp wide. */
    private fun faults(tag: String, width: Int): List<String> {
        val node = node(tag)
        val text = shown(node)
        val layout = layoutOf(node)
        val faults = ArrayList<String>()
        val boxPx = width * 2f
        if (node.size.width > boxPx + 0.5f) faults += "$tag \"$text\": wider than its box (${node.size.width} > $boxPx)"
        val last = layout.lineCount - 1
        if (layout.didOverflowWidth || layout.getLineRight(last) > layout.size.width + 0.5f || layout.getLineLeft(last) < -0.5f) faults += "$tag \"$text\": its line past its box"
        if (layout.multiParagraph.didExceedMaxLines) faults += "$tag \"$text\": more lines than allowed"
        if (text != words) {
            val body = text.removeSuffix("…")
            if (!text.endsWith("…") || body.contains('…')) faults += "$tag \"$text\": not one … at its end"
            if (body.lastOrNull()?.let { it.isWhitespace() || it in ".,;:·•-–—/([{&+|" } == true) faults += "$tag \"$text\": loose before its …"
            if (!words.startsWith(body)) faults += "$tag \"$text\": not the words' start"
            if (node.config.getOrNull(CutFrom) != words) faults += "$tag \"$text\": not marked as a cut of the words"
        }
        return faults
    }

    @Test
    fun everyWidthOneLineLeftAndCentredIsCleanlyCut() {
        compose.setContent {
            Column {
                for (width in widths) {
                    Box(Modifier.width(width.dp)) { CutText(words, Modifier.testTag("left$width"), style = style) }
                    Box(Modifier.width(width.dp)) { CutText(words, Modifier.testTag("centre$width"), style = style, textAlign = TextAlign.Center) }
                }
            }
        }
        compose.waitForIdle()
        val faults = widths.flatMap { faults("left$it", it) + faults("centre$it", it) }
        assertTrue("cleanly cut at every width:\n${faults.joinToString("\n")}", faults.isEmpty())
        // One line is cut where the room ends (the desktop's nowrap ellipsis), not at the last whole word.
        val narrow = shown(node("left99"))
        assertTrue("one line filled to its room (\"$narrow\")", narrow.removeSuffix("…").length > "The Extraordinarily".length)
    }

    @Test
    fun everyWidthTwoLinesIsCleanlyCut() {
        compose.setContent {
            Column {
                for (width in widths) {
                    Box(Modifier.width(width.dp)) { CutText(words, Modifier.testTag("two$width"), style = style, maxLines = 2) }
                    Box(Modifier.width(width.dp)) { CutText(words, Modifier.testTag("twocentre$width"), style = style, maxLines = 2, textAlign = TextAlign.Center) }
                }
            }
        }
        compose.waitForIdle()
        val faults = widths.flatMap { faults("two$it", it) + faults("twocentre$it", it) }
        assertTrue("cleanly cut at every width:\n${faults.joinToString("\n")}", faults.isEmpty())
    }

    @Test
    fun wordsThatFitStayWholeAndAMenusColumnSeesThemWhole() {
        compose.setContent {
            Column {
                Box(Modifier.width(400.dp)) { CutText("Short words", Modifier.testTag("fits"), style = style) }
                Column(Modifier.width(IntrinsicSize.Max)) {
                    CutText("A label", Modifier.testTag("label1"), style = style)
                    CutText("A much longer label in the menu", Modifier.testTag("label2"), style = style)
                }
            }
        }
        compose.waitForIdle()
        assertEquals("Short words", shown(node("fits")))
        assertNull("not marked as cut", node("fits").config.getOrNull(CutFrom))
        assertEquals("the longest label whole in its column (the column as wide as it)", "A much longer label in the menu", shown(node("label2")))
        assertNull("not marked as cut", node("label2").config.getOrNull(CutFrom))
    }

    /**
     * A title set balanced (LineBreak.Heading, as Type.DisplayTitle) that fits on one line is laid out exactly as the plain
     * style lays it out, and balanced words too long for their lines are cut as cleanly as the plain ones, at every width.
     * (How the lines are balanced is the platform's; this machine's text measures a pixel a character and wraps nothing,
     * so the drawings of Now Playing's title show it: PopupLookTest.)
     */
    @Test
    fun aBalancedTitleThatFitsIsAsThePlainOneAndIsCleanlyCut() {
        val title = "Compilation Song 2"
        val titleWidths = (18..30).toList()
        val balanced = style.copy(lineBreak = androidx.compose.ui.text.style.LineBreak.Heading)
        compose.setContent {
            val density = androidx.compose.ui.platform.LocalDensity.current
            Column {
                for (width in titleWidths) {
                    val box = with(density) { width.toDp() }
                    Box(Modifier.width(box)) { CutText(title, Modifier.testTag("plain$width"), style = style, maxLines = 2) }
                    Box(Modifier.width(box)) { CutText(title, Modifier.testTag("title$width"), style = balanced, maxLines = 2) }
                }
                for (width in widths) {
                    Box(Modifier.width(width.dp)) { CutText(words, Modifier.testTag("balanced$width"), style = balanced, maxLines = 2) }
                }
            }
        }
        compose.waitForIdle()
        titleWidths.forEach { width ->
            val plain = layoutOf(node("plain$width"))
            val titled = layoutOf(node("title$width"))
            assertEquals("at $width px: the title whole, on one line", title to 1, shown(node("title$width")) to titled.lineCount)
            assertEquals("at $width px: laid out as the plain style", plain.size to plain.getLineEnd(0), titled.size to titled.getLineEnd(0))
        }
        val faults = widths.flatMap { faults("balanced$it", it) }
        assertTrue("balanced, cleanly cut at every width:\n${faults.joinToString("\n")}", faults.isEmpty())
    }
}
