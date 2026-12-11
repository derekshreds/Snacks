package com.snacks.player.tv.data

import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject

/**
 * What this TV keeps for itself (the desktop's shell prefs): default quality, subtitle appearance, reduced motion and the
 * text size (the TV's own). The server keeps the profile's languages, subtitle mode and autoplay (`/me/preferences`), and
 * My List.
 */
data class DeviceSettings(
    val quality: String = "auto",
    val subtitleSize: String = "medium",
    val subtitleBackground: String = "shadow",
    val subtitleColor: String = "white",
    val reduceMotion: Boolean = false,
    /** The app's text size (Settings › Interface): one scale for every word on screen but the subtitles. */
    val textSize: String = "medium",
    /** Previews on Home (Settings › Interface): a silent clip of the title you rest on. Off until turned on. */
    val homePreviews: Boolean = false,
    /** Navigation sounds (Settings › Interface): the cursor's tick (NavSound). On until turned off. */
    val navigationSounds: Boolean = true,
    /** Now Playing's visualizer (its Visualizer button): a style of [SettingsOptions.MUSIC_VISUAL], Fluid until changed. */
    val musicVisual: String = "fluid",
)

/** One choice of a settings row. */
data class Choice(val value: String, val label: String)

/** The options (the desktop's settings.js lists; colour is the TV's own addition) and their rules. Pure: unit-tested. */
object SettingsOptions {
    val QUALITY = listOf(
        Choice("auto", "Auto"), Choice("original", "Original"), Choice("2160", "4K (2160p)"),
        Choice("1080", "1080p"), Choice("720", "720p"), Choice("480", "480p"),
    )
    val SUBTITLE_SIZE = listOf(Choice("small", "Small"), Choice("medium", "Medium"), Choice("large", "Large"), Choice("xlarge", "Extra large"))
    val SUBTITLE_BACKGROUND = listOf(Choice("none", "None"), Choice("shadow", "Shadow"), Choice("box", "Box"))
    val SUBTITLE_COLOR = listOf(Choice("white", "White"), Choice("yellow", "Yellow"))

    /** Now Playing's visualizer (the desktop's music/visuals/model.js): the four styles, then Off (the blurred cover). */
    val MUSIC_VISUAL = listOf(Choice("fluid", "Fluid"), Choice("dust", "Cover dust"), Choice("silk", "Silk"), Choice("ambient", "Ambient cover"), Choice("off", "Off"))

    /** The app's text size: Small (the sizes as designed), Medium (the default, an eighth larger), Large (a quarter). */
    val TEXT_SIZE = listOf(Choice("small", "Small"), Choice("medium", "Medium"), Choice("large", "Large"))

    /** The font scale of a text size (an unknown one: Medium's). */
    fun textScale(size: String): Float = when (size) {
        "small" -> 1f
        "large" -> 1.25f
        else -> 1.125f
    }
    val SUBTITLE_MODE = listOf(
        Choice("foreign", "Only for foreign audio"), Choice("always", "Always"), Choice("forced", "Forced only"), Choice("never", "Off"),
    )
    /** Which kind of subtitle track is picked first, in the subtitle language (the others there stand in). */
    val SUBTITLE_TYPE = listOf(Choice("regular", "Regular"), Choice("sdh", "SDH"), Choice("forced", "Forced"))
    /** The desktop's language list (ISO 639-2/B, as the server stores them). */
    val LANGUAGES = listOf("eng", "spa", "fre", "ger", "ita", "por", "jpn", "kor", "chi", "rus", "hin", "ara", "dut", "swe", "nor", "dan", "fin", "pol", "tur")

    /**
     * English names of the languages the server stores (ISO 639-2, B and T codes), as the desktop shows them: a fixed table,
     * independent of the platform's locale data (which need not know the B codes "fre", "ger", "chi", "dut").
     */
    private val NAMES = mapOf(
        "eng" to "English", "spa" to "Spanish", "fre" to "French", "fra" to "French", "ger" to "German", "deu" to "German",
        "ita" to "Italian", "por" to "Portuguese", "jpn" to "Japanese", "kor" to "Korean", "chi" to "Chinese", "zho" to "Chinese",
        "rus" to "Russian", "hin" to "Hindi", "ara" to "Arabic", "dut" to "Dutch", "nld" to "Dutch", "swe" to "Swedish",
        "nor" to "Norwegian", "dan" to "Danish", "fin" to "Finnish", "pol" to "Polish", "tur" to "Turkish",
    )

    /** "ger" → "German"; null → [none] (original audio / same as audio); a code outside the table is shown as it is. */
    fun languageName(code: String?, none: String): String =
        if (code.isNullOrBlank()) none else NAMES[code.lowercase()] ?: code

    /** A language row's menu: [none] first (null: original audio / same as audio), then the desktop's list by name. */
    fun languageChoices(none: String): List<Pair<String?, String>> =
        listOf<Pair<String?, String>>(null to none) + LANGUAGES.map { it to languageName(it, none) }

    fun label(options: List<Choice>, value: String?): String = options.firstOrNull { it.value == value }?.label ?: options.first().label

    /** Stored values are checked: anything unknown falls back to the default. */
    fun sanitize(settings: DeviceSettings): DeviceSettings {
        val defaults = DeviceSettings()
        fun pick(options: List<Choice>, value: String, fallback: String) = if (options.any { it.value == value }) value else fallback
        return settings.copy(
            quality = pick(QUALITY, settings.quality, defaults.quality),
            subtitleSize = pick(SUBTITLE_SIZE, settings.subtitleSize, defaults.subtitleSize),
            subtitleBackground = pick(SUBTITLE_BACKGROUND, settings.subtitleBackground, defaults.subtitleBackground),
            subtitleColor = pick(SUBTITLE_COLOR, settings.subtitleColor, defaults.subtitleColor),
            textSize = pick(TEXT_SIZE, settings.textSize, defaults.textSize),
            musicVisual = pick(MUSIC_VISUAL, settings.musicVisual, defaults.musicVisual),
        )
    }

    /**
     * The `PUT /me/preferences` body for one changed member: only that member, a Boolean as a boolean, and a cleared
     * language (null) written as JSON null, which the server reads as "clear it" (left out, it would mean "unchanged").
     */
    fun preferenceChange(name: String, value: Any?): JsonObject = buildJsonObject {
        put(
            name,
            when (value) {
                null -> JsonNull
                is Boolean -> JsonPrimitive(value)
                else -> JsonPrimitive(value.toString())
            },
        )
    }

    /** The session's `quality`: what the viewer chose as default (Auto adapts, a number caps the ladder). */
    fun sessionQuality(settings: DeviceSettings): String = settings.quality
}

/**
 * One subtitle cue's look, in pixels, shared by the player and the Settings preview so they can never diverge (the
 * desktop's `.sub-text`, renderer/css/player.css:664-681, and `.subtitle-preview span`, settings.css:103-119): weight 600,
 * line height 1.3 × the size, padding 0.04em × 0.3em, corners 0.14em; white or yellow; a shadow, a box (black .74) or a
 * thin edge.
 */
data class CueStyle(
    val fontPx: Float,
    val lineHeightPx: Float,
    val text: Long,
    val background: Long,
    val shadow: Boolean,
    val edge: Boolean,
    val padHPx: Float,
    val padVPx: Float,
    val radiusPx: Float,
)

object SubtitleStyle {
    /** The desktop's cue line height (player.css:672; settings.css:107). */
    const val LINE_HEIGHT = 1.3f

    /** Player sizes as a fraction of the picture height (player.css:625, 637-639: 3.1 / 3.9 / 4.8 / 5.9 vh). */
    fun playerFraction(size: String): Float = when (size) {
        "small" -> 0.031f
        "large" -> 0.048f
        "xlarge" -> 0.059f
        else -> 0.039f
    }

    /** Preview sizes in rem (settings.css:90, 114-116: 1.05 / 1.35 / 1.7 / 2.1). */
    fun previewRem(size: String): Float = when (size) {
        "small" -> 1.05f
        "large" -> 1.7f
        "xlarge" -> 2.1f
        else -> 1.35f
    }

    /** The cue look at [fontPx]: everything but the size comes from here, for the player and the preview alike. */
    fun cue(settings: DeviceSettings, fontPx: Float): CueStyle = CueStyle(
        fontPx = fontPx,
        lineHeightPx = fontPx * LINE_HEIGHT,
        text = if (settings.subtitleColor == "yellow") 0xFFFFE14DL else 0xFFFFFFFFL,
        background = if (settings.subtitleBackground == "box") 0xBD000000L else 0x00000000L,
        shadow = settings.subtitleBackground == "shadow",
        edge = settings.subtitleBackground == "none",
        padHPx = fontPx * 0.3f,
        padVPx = fontPx * 0.04f,
        radiusPx = fontPx * 0.14f,
    )

    /** The player's cues for a picture [videoHeightPx] tall. */
    fun player(settings: DeviceSettings, videoHeightPx: Float): CueStyle = cue(settings, playerFraction(settings.subtitleSize) * videoHeightPx)

    /** The Settings preview's sample line, with the TV root size [remPx] (23 px at 1920×1080). */
    fun preview(settings: DeviceSettings, remPx: Float): CueStyle = cue(settings, previewRem(settings.subtitleSize) * remPx)
}

/** The device settings, kept in a [KeyValueStore]. */
class SettingsStore(private val store: KeyValueStore) {
    fun load(): DeviceSettings = SettingsOptions.sanitize(
        DeviceSettings(
            quality = store.get(QUALITY) ?: "auto",
            subtitleSize = store.get(SIZE) ?: "medium",
            subtitleBackground = store.get(BACKGROUND) ?: "shadow",
            subtitleColor = store.get(COLOR) ?: "white",
            reduceMotion = store.get(MOTION) == "true",
            textSize = store.get(TEXT) ?: "medium",
            homePreviews = store.get(PREVIEWS) == "true",
            navigationSounds = store.get(SOUNDS) != "false",
            musicVisual = store.get(VISUAL) ?: "fluid",
        ),
    )

    fun save(settings: DeviceSettings) {
        store.set(QUALITY, settings.quality)
        store.set(SIZE, settings.subtitleSize)
        store.set(BACKGROUND, settings.subtitleBackground)
        store.set(COLOR, settings.subtitleColor)
        store.set(MOTION, settings.reduceMotion.toString())
        store.set(TEXT, settings.textSize)
        store.set(PREVIEWS, settings.homePreviews.toString())
        store.set(SOUNDS, settings.navigationSounds.toString())
        store.set(VISUAL, settings.musicVisual)
    }

    private companion object {
        const val QUALITY = "settings.quality"
        const val SIZE = "settings.subtitleSize"
        const val BACKGROUND = "settings.subtitleBackground"
        const val COLOR = "settings.subtitleColor"
        const val MOTION = "settings.reduceMotion"
        const val TEXT = "settings.textSize"
        const val PREVIEWS = "settings.homePreviews"
        const val SOUNDS = "settings.navigationSounds"
        const val VISUAL = "settings.musicVisual"
    }
}
