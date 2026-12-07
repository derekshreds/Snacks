package com.snacks.player.tv.ui

import androidx.compose.foundation.layout.Spacer
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.drawscope.ContentDrawScope
import androidx.compose.ui.graphics.drawscope.clipRect
import androidx.compose.ui.graphics.takeOrElse
import androidx.compose.ui.layout.FirstBaseline
import androidx.compose.ui.layout.IntrinsicMeasurable
import androidx.compose.ui.layout.IntrinsicMeasureScope
import androidx.compose.ui.layout.LastBaseline
import androidx.compose.ui.layout.Measurable
import androidx.compose.ui.layout.MeasureResult
import androidx.compose.ui.layout.MeasureScope
import androidx.compose.ui.node.DrawModifierNode
import androidx.compose.ui.node.LayoutModifierNode
import androidx.compose.ui.node.ModifierNodeElement
import androidx.compose.ui.node.SemanticsModifierNode
import androidx.compose.ui.node.invalidateDraw
import androidx.compose.ui.node.invalidateMeasurement
import androidx.compose.ui.node.invalidateSemantics
import androidx.compose.ui.platform.InspectorInfo
import androidx.compose.ui.semantics.SemanticsPropertyKey
import androidx.compose.ui.semantics.SemanticsPropertyReceiver
import androidx.compose.ui.semantics.getTextLayoutResult
import androidx.compose.ui.semantics.text
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.TextLayoutResult
import androidx.compose.ui.text.TextMeasurer
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.drawText
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Constraints
import kotlin.math.ceil
import kotlin.math.roundToInt

/**
 * Words that may not all fit in their place, cut to it cleanly: the words that fit, then one "…", never a space or a stray
 * stop before it, never drawn past the place's edge. One line is cut where the room ends (as the desktop's nowrap
 * ellipsis); more lines wrap at words and the last one is cut. The platform's own ellipsis put "…" after whatever the
 * line ended in (a space, a full stop), and on a centred line could draw it past the edge, clipped to ".." or ".". The
 * cut is made as the words are measured, so no frame ever shows them otherwise. Everything else is as [androidx.tv.material3.Text].
 */
@Composable
fun CutText(
    text: String,
    modifier: Modifier = Modifier,
    style: TextStyle = androidx.tv.material3.LocalTextStyle.current,
    color: Color = Color.Unspecified,
    maxLines: Int = 1,
    textAlign: TextAlign? = null,
    onTextLayout: ((TextLayoutResult) -> Unit)? = null,
) {
    if (com.snacks.player.tv.PerfSwitches.plainText) {
        // (Timing builds, `plaintext`:) the platform's Text and ellipsis, as before CutText, to measure what this costs.
        androidx.tv.material3.Text(
            text, modifier, color = color, style = style, maxLines = maxLines, textAlign = textAlign,
            overflow = TextOverflow.Ellipsis, onTextLayout = onTextLayout ?: {},
        )
        return
    }
    val measurer = CutMeasurers.of(
        androidx.compose.ui.platform.LocalFontFamilyResolver.current,
        androidx.compose.ui.platform.LocalDensity.current,
        androidx.compose.ui.platform.LocalLayoutDirection.current,
    )
    val ink = color.takeOrElse { style.color.takeOrElse { androidx.tv.material3.LocalContentColor.current } }
    val merged = style.merge(TextStyle(color = ink, textAlign = textAlign ?: TextAlign.Unspecified))
    Spacer(modifier.then(CutTextElement(text, merged, maxLines.coerceAtLeast(1), measurer, onTextLayout)))
}

/** Semantics: the whole words a cut line stands for (its text is the cut, ending in "…"). */
val CutFrom = SemanticsPropertyKey<String>("CutFrom")
var SemanticsPropertyReceiver.cutFrom by CutFrom

/** How the words are cut ([CutText]). */
internal object Cuts {
    const val MARK = "…"

    /** What may not stand just before the mark: it goes with the words cut. */
    private const val LOOSE = ".,;:·•-–—/([{&+|…"

    /** The cut made for these words in this style, lines and width (by this measurer: its density and direction). */
    private data class Made(val words: String, val style: TextStyle, val maxLines: Int, val width: Int, val measurer: TextMeasurer)

    /** Cuts made, kept: a cut text composed again (scrolled back on, or the same words again) is not cut again. */
    private val made = android.util.LruCache<Made, String>(CUTS_KEPT)

    /** How many cuts have been worked out (not taken from those kept): for the tests. */
    internal var workedOut = 0

    /** [words] laid out in [constraints]: whole when they fit, else cut to end in one [MARK]. */
    fun layout(measurer: TextMeasurer, words: String, style: TextStyle, maxLines: Int, constraints: Constraints): TextLayoutResult {
        // A title set balanced (LineBreak.Heading) that fits on one line is laid out as before, on one line (balancing can
        // break a line that only just fits); only one that wraps is balanced over its lines.
        if (maxLines > 1 && style.lineBreak == androidx.compose.ui.text.style.LineBreak.Heading) {
            val plain = layout(measurer, words, style.copy(lineBreak = androidx.compose.ui.text.style.LineBreak.Unspecified), maxLines, constraints)
            if (plain.lineCount <= 1 && plain.layoutInput.text.text == words) return plain
        }
        val oneLine = maxLines == 1
        // Words that fit on one line, in room from nothing (a row's or a column's): laid out as wide as their words, which
        // is the same one-line paragraph and size at any width they fit in, however many lines they may take, so the
        // measurer keeps one layout for these words wherever they stand (a stage's facts, dots and chips, the same title
        // after title). Words that do not fit on one line go on as below.
        if (constraints.minWidth == 0 && constraints.minHeight == 0) {
            val free = measurer.measure(words, style, TextOverflow.Clip, softWrap = false, maxLines = 1)
            if (free.size.width <= constraints.maxWidth && free.size.height <= constraints.maxHeight && !overflows(free, constraints.maxWidth)) return free
        }
        fun measure(shown: String) = measurer.measure(shown, style, TextOverflow.Clip, softWrap = !oneLine, maxLines = maxLines, constraints = constraints)
        val key = if (constraints.hasBoundedWidth) Made(words, style, maxLines, constraints.maxWidth, measurer) else null
        key?.let { made.get(it) }?.let { kept ->
            val again = measure(kept)
            if (!overflows(again, constraints.maxWidth)) return again
        }
        val whole = measure(words)
        if (key == null || !overflows(whole, constraints.maxWidth)) return whole
        workedOut++
        val mark = measurer.measure(MARK, style, TextOverflow.Clip, softWrap = false, maxLines = 1).size.width
        var shown = whole
        var source = words
        repeat(CUT_TRIES) {
            val cut = cutOf(shown, source, maxLines, constraints.maxWidth, mark)
            if (cut == source) return shown
            val next = measure(cut)
            if (!overflows(next, constraints.maxWidth)) {
                made.put(key, cut)
                return next
            }
            shown = next
            source = cut
        }
        return shown
    }

    /**
     * [words] laid out ahead as [seen]'s were (its measurer, lines and room; [style], its style unless given), so the
     * shared measurer keeps their layout, and their cut, for when they show there.
     */
    fun warm(seen: androidx.compose.ui.text.TextLayoutInput, words: String, style: TextStyle = seen.style) {
        layout(CutMeasurers.of(seen.fontFamilyResolver, seen.density, seen.layoutDirection), words, style, seen.maxLines, seen.constraints)
    }

    /** Whether [layout]'s words go past its lines (more lines than allowed) or a line past its box. */
    private fun overflows(layout: TextLayoutResult, width: Int): Boolean =
        layout.multiParagraph.didExceedMaxLines || layout.didOverflowWidth ||
            layout.getLineEnd(layout.lineCount - 1) < layout.layoutInput.text.length ||
            (0 until layout.lineCount).any { wider(layout, it, width) }

    /** Whether line [line] of [layout] goes past a box [width] wide (a word too long to break, on one line). */
    private fun wider(layout: TextLayoutResult, line: Int, width: Int) =
        layout.getLineRight(line) > width + 0.5f || layout.getLineLeft(line) < -0.5f

    /**
     * From [layout] (of [source], too long): the words that fit with the mark on the last line kept, without what may not
     * stand before the mark, and the mark.
     */
    internal fun cutOf(layout: TextLayoutResult, source: String, maxLines: Int, width: Int, mark: Int): String {
        val words = source.removeSuffix(MARK)
        // The last line shown, or an earlier one already past the box (a word too long to break): the cut is made there.
        val lines = minOf(maxLines, layout.lineCount)
        val line = (0 until lines).firstOrNull { wider(layout, it, width) } ?: (lines - 1)
        val start = layout.getLineStart(line).coerceAtMost(words.length)
        var end = layout.getLineEnd(line, visibleEnd = true).coerceIn(start, words.length)
        val room = (width - mark).toFloat()
        fun span(until: Int): Float {
            if (until <= start) return 0f
            val first = layout.getBoundingBox(start)
            val last = layout.getBoundingBox(until - 1)
            return maxOf(first.right, last.right) - minOf(first.left, last.left)
        }
        // (A line far too long: straight to about where the room ends, then back a character at a time.)
        if (span(end) > room) {
            val left = layout.getBoundingBox(start).left
            val middle = (layout.getLineTop(line) + layout.getLineBottom(line)) / 2f
            end = minOf(end, layout.getOffsetForPosition(Offset(left + room, middle)) + 1).coerceAtLeast(start)
        }
        val characters = java.text.BreakIterator.getCharacterInstance().apply { setText(words) }
        while (end > start && (span(end) > room || !characters.isBoundary(end))) {
            val before = characters.preceding(end)
            end = if (before == java.text.BreakIterator.DONE) start else maxOf(before, start)
        }
        val kept = words.substring(0, end)
        val clean = kept.trimEnd { it.isWhitespace() || it in LOOSE }
        return (clean.ifEmpty { kept.trimEnd() }) + MARK
    }
}

/** Measures a cut each time (the words, a narrower place): at most this many in turn. */
private const val CUT_TRIES = 6

/** Cuts kept ([Cuts]): a screen's worth of captions and more. */
private const val CUTS_KEPT = 512

/** Laid-out words kept by the shared measurer ([CutMeasurers]): a grid's captions scrolled away and back. */
private const val LAYOUTS_KEPT = 256

/**
 * One measurer for every cut text of a density, font scale and direction (a menu's window has its own text size), so
 * its laid-out words are kept for them all: a caption composed again as a grid scrolls is not laid out again. Main
 * thread only, as composition and layout are.
 */
internal object CutMeasurers {
    private val measurers = LinkedHashMap<Any, TextMeasurer>()

    fun of(fonts: androidx.compose.ui.text.font.FontFamily.Resolver, density: androidx.compose.ui.unit.Density, direction: androidx.compose.ui.unit.LayoutDirection): TextMeasurer {
        val key = listOf(fonts, density.density, density.fontScale, direction)
        measurers[key]?.let { return it }
        if (measurers.size >= MEASURERS_KEPT) measurers.remove(measurers.keys.first())
        return TextMeasurer(fonts, androidx.compose.ui.unit.Density(density.density, density.fontScale), direction, LAYOUTS_KEPT).also { measurers[key] = it }
    }
}

/** Measurers kept (text sizes and windows in use). */
private const val MEASURERS_KEPT = 8

private data class CutTextElement(
    val words: String,
    val style: TextStyle,
    val maxLines: Int,
    val measurer: TextMeasurer,
    val onTextLayout: ((TextLayoutResult) -> Unit)?,
) : ModifierNodeElement<CutTextNode>() {
    override fun create() = CutTextNode(words, style, maxLines, measurer, onTextLayout)

    override fun update(node: CutTextNode) = node.update(words, style, maxLines, measurer, onTextLayout)

    override fun InspectorInfo.inspectableProperties() {
        name = "cutText"
    }
}

private class CutTextNode(
    private var words: String,
    private var style: TextStyle,
    private var maxLines: Int,
    private var measurer: TextMeasurer,
    private var onTextLayout: ((TextLayoutResult) -> Unit)?,
) : Modifier.Node(), LayoutModifierNode, DrawModifierNode, SemanticsModifierNode {
    private var laidOut: TextLayoutResult? = null
    private var shown: String = words

    fun update(words: String, style: TextStyle, maxLines: Int, measurer: TextMeasurer, onTextLayout: ((TextLayoutResult) -> Unit)?) {
        val layoutChanged = words != this.words || maxLines != this.maxLines || measurer !== this.measurer ||
            !style.hasSameLayoutAffectingAttributes(this.style)
        val drawChanged = style != this.style
        this.words = words
        this.style = style
        this.maxLines = maxLines
        this.measurer = measurer
        this.onTextLayout = onTextLayout
        if (layoutChanged) {
            invalidateMeasurement()
            invalidateSemantics()
        }
        if (layoutChanged || drawChanged) invalidateDraw()
    }

    private fun layoutIn(constraints: Constraints) = Cuts.layout(measurer, words, style, maxLines, constraints)

    override fun MeasureScope.measure(measurable: Measurable, constraints: Constraints): MeasureResult {
        val result = layoutIn(constraints)
        if (result !== laidOut) {
            laidOut = result
            invalidateDraw()
        }
        val now = result.layoutInput.text.text
        if (now != shown) {
            shown = now
            invalidateSemantics()
        }
        onTextLayout?.invoke(result)
        val placeable = measurable.measure(Constraints.fixed(result.size.width, result.size.height))
        return layout(
            result.size.width, result.size.height,
            mapOf(FirstBaseline to result.firstBaseline.roundToInt(), LastBaseline to result.lastBaseline.roundToInt()),
        ) { placeable.place(0, 0) }
    }

    override fun IntrinsicMeasureScope.minIntrinsicWidth(measurable: IntrinsicMeasurable, height: Int): Int =
        ceil(layoutIn(Constraints()).multiParagraph.intrinsics.minIntrinsicWidth).toInt()

    override fun IntrinsicMeasureScope.maxIntrinsicWidth(measurable: IntrinsicMeasurable, height: Int): Int =
        ceil(layoutIn(Constraints()).multiParagraph.intrinsics.maxIntrinsicWidth).toInt()

    override fun IntrinsicMeasureScope.minIntrinsicHeight(measurable: IntrinsicMeasurable, width: Int): Int =
        layoutIn(Constraints(maxWidth = width)).size.height

    override fun IntrinsicMeasureScope.maxIntrinsicHeight(measurable: IntrinsicMeasurable, width: Int): Int =
        layoutIn(Constraints(maxWidth = width)).size.height

    override fun ContentDrawScope.draw() {
        laidOut?.let { result ->
            if (result.hasVisualOverflow) clipRect { drawText(result, color = style.color) } else drawText(result, color = style.color)
        }
        drawContent()
    }

    override fun SemanticsPropertyReceiver.applySemantics() {
        text = AnnotatedString(shown)
        if (shown != words) cutFrom = words
        getTextLayoutResult { results ->
            val result = laidOut ?: return@getTextLayoutResult false
            results.add(result)
            true
        }
    }
}
