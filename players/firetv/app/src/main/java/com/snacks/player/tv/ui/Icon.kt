package com.snacks.player.tv.ui

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.size
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.withTransform
import androidx.compose.ui.graphics.vector.PathParser
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.em
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text

/**
 * One of the desktop's icons (components.css .icon): round caps and joins, a stroke that does not scale with the icon
 * (2 px up to 26 px icons, 3 px from 28 px at 1080p, so 1 dp and 1.5 dp here). Transport glyphs are filled; a knockout
 * mark is drawn in [knockout], the colour behind the icon.
 */
@Composable
fun SnacksIcon(
    name: String,
    color: Color,
    size: Dp,
    modifier: Modifier = Modifier,
    stroke: Dp = if (size >= 14.dp) 1.5.dp else 1.dp,
    knockout: Color = Palette.Canvas,
    fill: Boolean? = null,
) {
    val parts = IconPaths.ALL[name] ?: IconPaths.ALL.getValue("info")
    val filled = fill ?: (name in IconPaths.FILLED)
    val paths = remember(name) { parts.map { PathParser().parsePathString(it.d).toPath() to it.kind } }
    Box(modifier.size(size), contentAlignment = Alignment.Center) {
        Canvas(Modifier.fillMaxSize()) {
            val scale = this.size.minDimension / 24f
            val width = stroke.toPx() / scale
            val line = Stroke(width = width, cap = StrokeCap.Round, join = StrokeJoin.Round)
            withTransform({ scale(scale, scale, Offset.Zero) }) {
                paths.forEach { (path, kind) ->
                    when {
                        kind == 1 || (filled && kind == 0) -> drawPath(path, color)
                        kind == 2 -> drawPath(path, knockout, style = line)
                        else -> drawPath(path, color, style = line)
                    }
                }
            }
        }
        if (name in IconPaths.NUMERAL) {
            Text(
                "10",
                modifier = Modifier.offset(y = size / 24f),
                style = TextStyle(fontFamily = Inter, fontWeight = FontWeight.SemiBold, fontSize = (size.value * 7.5f / 24f).sp, letterSpacing = (-0.02).em),
                color = color,
            )
        }
    }
}
