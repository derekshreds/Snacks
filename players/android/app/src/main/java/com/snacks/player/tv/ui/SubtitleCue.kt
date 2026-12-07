package com.snacks.player.tv.ui

import androidx.compose.foundation.layout.padding
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Shadow
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.TextLayoutResult
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.LineHeightStyle
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text
import com.snacks.player.tv.data.CueStyle

/**
 * A subtitle cue drawn from a [CueStyle] (the same function for the player and the Settings preview): line height 1.3 ×
 * the size, centred; in the box style each line gets its own rounded box (box-decoration-break: clone).
 */
@Composable
fun SubtitleCue(text: AnnotatedString, style: CueStyle, modifier: Modifier = Modifier) {
    val density = LocalDensity.current
    val fontSp = with(density) { style.fontPx.toSp() }
    val lineSp = with(density) { style.lineHeightPx.toSp() }
    var layout by remember { mutableStateOf<TextLayoutResult?>(null) }
    val box = Color(style.background.toInt())
    Text(
        text,
        modifier = modifier
            .drawBehind {
                val result = layout ?: return@drawBehind
                if (style.background ushr 24 == 0L) return@drawBehind
                for (line in 0 until result.lineCount) {
                    val left = result.getLineLeft(line) - style.padHPx
                    val right = result.getLineRight(line) + style.padHPx
                    val top = result.getLineTop(line) + (style.lineHeightPx - style.fontPx) / 2f - style.padVPx
                    val bottom = result.getLineBottom(line) - (style.lineHeightPx - style.fontPx) / 2f + style.padVPx
                    drawRoundRect(box, Offset(left, top), Size(right - left, bottom - top), CornerRadius(style.radiusPx, style.radiusPx))
                }
            }
            .padding(horizontal = with(density) { style.padHPx.toDp() }),
        onTextLayout = { layout = it },
        style = TextStyle(
            fontFamily = Inter,
            fontWeight = FontWeight.SemiBold,
            fontSize = fontSp,
            lineHeight = lineSp,
            lineHeightStyle = LineHeightStyle(LineHeightStyle.Alignment.Center, LineHeightStyle.Trim.None),
            color = Color(style.text.toInt()),
            textAlign = TextAlign.Center,
            shadow = when {
                style.shadow -> Shadow(Color(0xF2000000), Offset(0f, style.fontPx * 0.04f), style.fontPx * 0.18f)
                style.edge -> Shadow(Color(0xF2000000), Offset.Zero, style.fontPx * 0.06f)
                else -> null
            },
        ),
    )
}

/** Cue text with the italic and bold of the subtitle file kept (Android spans → AnnotatedString). */
fun cueText(source: CharSequence): AnnotatedString {
    val spanned = source as? android.text.Spanned ?: return AnnotatedString(source.toString())
    return androidx.compose.ui.text.buildAnnotatedString {
        append(spanned.toString())
        for (span in spanned.getSpans(0, spanned.length, android.text.style.StyleSpan::class.java)) {
            val start = spanned.getSpanStart(span)
            val end = spanned.getSpanEnd(span)
            val style = when (span.style) {
                android.graphics.Typeface.ITALIC -> androidx.compose.ui.text.SpanStyle(fontStyle = androidx.compose.ui.text.font.FontStyle.Italic)
                android.graphics.Typeface.BOLD -> androidx.compose.ui.text.SpanStyle(fontWeight = FontWeight.ExtraBold)
                android.graphics.Typeface.BOLD_ITALIC -> androidx.compose.ui.text.SpanStyle(fontWeight = FontWeight.ExtraBold, fontStyle = androidx.compose.ui.text.font.FontStyle.Italic)
                else -> null
            } ?: continue
            if (start in 0..end) addStyle(style, start, end)
        }
    }
}
