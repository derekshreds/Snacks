package com.snacks.player.tv.ui

import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.ExperimentalTextApi
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.Font
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontVariation
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.em
import androidx.compose.ui.unit.sp
import com.snacks.player.tv.R
import androidx.tv.material3.MaterialTheme
import androidx.tv.material3.Typography
import androidx.tv.material3.darkColorScheme

/** The desktop player's tokens (renderer/css/tokens.css): a near-black canvas, violet used sparingly, white focus. */
object Palette {
    val Canvas = Color(0xFF07080C)
    val Surface1 = Color(0xFF0D0F15)
    val Surface2 = Color(0xFF14161E)
    val Surface3 = Color(0xFF1B1E28)
    val Surface4 = Color(0xFF232633)
    val Text = Color(0xFFF4F5F8)
    val Text2 = Color(0xBDECEEF4)
    val Text3 = Color(0x8FECEEF4)
    val Accent = Color(0xFF8F7BFF)
    val AccentDeep = Color(0xFF6A2BD9)
    val Focus = Color.White
    val Danger = Color(0xFFFF9A9A)
    val Hairline = Color(0x24FFFFFF)
    /** The current platter (focus): white under a dark label; violet is never focus. */
    val Platter = Color(0xFFF4F5F8)
    val OnPlatter = Color(0xFF0A0B10)
    /** Platters at rest: secondary .12, primary rest .86 of white, selected tab .14, a brightened content row .10. */
    val PlatterRest = Color(0x1FFFFFFF)
    val PrimaryRest = Color(0xDBF4F5F8)
    val PlatterSelected = Color(0x24FFFFFF)
    val RowCurrent = Color(0x1AFFFFFF)
    val Warning = Color(0xFFFFC35A)
    val Rating = Color(0xFFFFD166)

    /** Text over artwork stays readable: left and bottom scrims (tokens.css --scrim-left / --scrim-bottom). */
    val ScrimLeft = Brush.horizontalGradient(
        0f to Color(0xEB07080C), 0.30f to Color(0xB307080C), 0.62f to Color(0x2607080C), 0.80f to Color(0x0007080C),
    )
    val ScrimBottom = Brush.verticalGradient(
        0f to Color(0x0007080C), 0.45f to Color(0x5907080C), 0.78f to Color(0xD907080C), 1f to Color(0xFF07080C),
    )
    val ScrimTop = Brush.verticalGradient(0f to Color(0xB307080C), 1f to Color(0x0007080C))
}

/**
 * Inter (OFL), the closest open match to the desktop's system face (SF Pro), one variable file at the desktop's weights
 * 400 / 500 / 600 / 700 / 800 (renderer/css/tokens.css:43-47).
 */
@OptIn(ExperimentalTextApi::class)
val Inter = FontFamily(
    Font(R.font.inter, FontWeight.Normal, variationSettings = FontVariation.Settings(FontVariation.weight(400))),
    Font(R.font.inter, FontWeight.Medium, variationSettings = FontVariation.Settings(FontVariation.weight(500))),
    Font(R.font.inter, FontWeight.SemiBold, variationSettings = FontVariation.Settings(FontVariation.weight(600))),
    Font(R.font.inter, FontWeight.Bold, variationSettings = FontVariation.Settings(FontVariation.weight(700))),
    Font(R.font.inter, FontWeight.ExtraBold, variationSettings = FontVariation.Settings(FontVariation.weight(800))),
)

/**
 * The desktop's TV-mode type scale (root 23 px at 1920×1080, desktop-ref/index.md "Type scale"), at the TV's 960×540 dp:
 * px / 2. Tracking: titles −0.012em, display −0.025em, body −0.003em.
 */
object Type {
    /** "Who's watching?" (display-xl 95.9 px). */
    val DisplayXl = TextStyle(fontFamily = Inter, fontSize = 48.sp, fontWeight = FontWeight.Bold, lineHeight = 50.sp, letterSpacing = (-0.025).em)
    /** Detail page title without a logo (86.6 px, line-height 1, −0.03em). */
    val DetailTitle = TextStyle(fontFamily = Inter, fontSize = 43.sp, fontWeight = FontWeight.Bold, lineHeight = 43.sp, letterSpacing = (-0.03).em)
    /** Person name (64.9 px measured), album and Now Playing titles (display 63.25 px). */
    val Display = TextStyle(fontFamily = Inter, fontSize = 32.sp, fontWeight = FontWeight.Bold, lineHeight = 36.sp, letterSpacing = (-0.025).em)

    /**
     * A big title that can wrap to a second line (Now Playing, an album, an artist, a person, a title page, the stage, the
     * player's start): its lines balanced (LineBreak.Heading; the desktop's `text-wrap: balance`, base.css:49, music.css:393,
     * detail.css:140), "Compilation / Song 2", never a word left alone on the second line. One line as before.
     */
    val DisplayTitle = Display.copy(lineBreak = androidx.compose.ui.text.style.LineBreak.Heading)
    val DisplayXlTitle = DisplayXl.copy(lineBreak = androidx.compose.ui.text.style.LineBreak.Heading)
    val DetailTitleBalanced = DetailTitle.copy(lineBreak = androidx.compose.ui.text.style.LineBreak.Heading)
    /** Detail information lines: meta and overview 26 px (overview line-height 38). */
    val Info = TextStyle(fontFamily = Inter, fontSize = 13.sp, lineHeight = 19.sp, letterSpacing = (-0.003).em)
    /** People, episode meta, cast names, facts: 24 px. */
    val InfoSmall = TextStyle(fontFamily = Inter, fontSize = 12.sp, lineHeight = 16.sp, letterSpacing = (-0.003).em)
    /** Row and section headings: 30 px semibold. */
    val RowHeading = TextStyle(fontFamily = Inter, fontSize = 15.sp, fontWeight = FontWeight.SemiBold, lineHeight = 20.sp, letterSpacing = (-0.012).em)
}

private val SnacksTypography = Typography(
    // title-lg 46 px: page titles.
    displaySmall = TextStyle(fontFamily = Inter, fontSize = 23.sp, fontWeight = FontWeight.Bold, lineHeight = 28.sp, letterSpacing = (-0.012).em),
    // title 34.5 px: player title, settings heading.
    headlineSmall = TextStyle(fontFamily = Inter, fontSize = 17.sp, fontWeight = FontWeight.SemiBold, lineHeight = 22.sp, letterSpacing = (-0.012).em),
    // 30 px semibold: row headings.
    titleMedium = TextStyle(fontFamily = Inter, fontSize = 15.sp, fontWeight = FontWeight.SemiBold, lineHeight = 20.sp, letterSpacing = (-0.012).em),
    // card title 21.56 px, 500.
    titleSmall = TextStyle(fontFamily = Inter, fontSize = 11.sp, fontWeight = FontWeight.Medium, lineHeight = 15.sp),
    // body-lg 24.4 px.
    bodyLarge = TextStyle(fontFamily = Inter, fontSize = 12.sp, lineHeight = 17.sp, letterSpacing = (-0.003).em),
    // body 21.56 px: settings rows, body text.
    bodyMedium = TextStyle(fontFamily = Inter, fontSize = 11.sp, lineHeight = 16.sp, letterSpacing = (-0.003).em),
    // buttons: body 21.56 px, 600.
    labelLarge = TextStyle(fontFamily = Inter, fontSize = 11.sp, fontWeight = FontWeight.SemiBold, lineHeight = 15.sp),
    // caption 18.7 px: meta lines, card subtitles.
    labelMedium = TextStyle(fontFamily = Inter, fontSize = 9.5.sp, fontWeight = FontWeight.Medium, lineHeight = 13.sp),
    // micro 17.25 px: badges.
    labelSmall = TextStyle(fontFamily = Inter, fontSize = 8.5.sp, fontWeight = FontWeight.SemiBold, lineHeight = 11.sp),
)

@Composable
fun SnacksTheme(content: @Composable () -> Unit) {
    MaterialTheme(
        colorScheme = darkColorScheme(
            primary = Palette.Text,
            onPrimary = Palette.Canvas,
            secondary = Palette.Accent,
            background = Palette.Canvas,
            onBackground = Palette.Text,
            surface = Palette.Surface2,
            onSurface = Palette.Text,
            surfaceVariant = Palette.Surface3,
            onSurfaceVariant = Palette.Text2,
            border = Palette.Focus,
            error = Palette.Danger,
        ),
        typography = SnacksTypography,
        content = content,
    )
}
