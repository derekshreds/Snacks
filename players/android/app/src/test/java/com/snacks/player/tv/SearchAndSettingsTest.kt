package com.snacks.player.tv

import com.snacks.player.tv.api.Item
import com.snacks.player.tv.api.SearchGroup
import com.snacks.player.tv.api.SearchPage
import com.snacks.player.tv.data.DeviceSettings
import com.snacks.player.tv.data.KeyValueStore
import com.snacks.player.tv.data.RecentSearches
import com.snacks.player.tv.data.SearchModel
import com.snacks.player.tv.data.SettingsOptions
import com.snacks.player.tv.data.SettingsStore
import com.snacks.player.tv.data.SubtitleStyle
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class SearchAndSettingsTest {

    private class MapStore : KeyValueStore {
        val values = HashMap<String, String>()
        override fun get(key: String): String? = values[key]
        override fun set(key: String, value: String?) {
            if (value == null) values.remove(key) else values[key] = value
        }
    }

    /* ---------- Search (search-model.js) ---------- */

    @Test
    fun aQueryIsTrimmedCollapsedAndCapped() {
        assertEquals("dune part two", SearchModel.normalize("  dune \t part\n two "))
        assertEquals(200, SearchModel.normalize("x".repeat(500)).length)
    }

    @Test
    fun resultsShowNonEmptyGroupsInTheDesktopsOrder() {
        val page = SearchPage(
            "dune",
            listOf(
                SearchGroup("track", listOf(Item(5, "track", "Dune Theme"))),
                SearchGroup("movie", listOf(Item(1, "movie", "Dune"))),
                SearchGroup("show", emptyList()),
                SearchGroup("album", listOf(Item(9, "album", "Dune OST"))),
            ),
        )
        val groups = SearchModel.visibleGroups(page)
        assertEquals(listOf("movie", "album", "track"), groups.map { it.type })
        assertEquals(listOf("Movies", "Albums", "Songs"), groups.map { it.label })
    }

    @Test
    fun recentSearchesKeepTheNewestEightWithoutRepeats() {
        val store = MapStore()
        val recents = RecentSearches(store, "search.recent.1")
        (1..9).forEach { recents.add("query $it") }
        recents.add("QUERY 5")
        val list = recents.list()
        assertEquals(8, list.size)
        assertEquals("QUERY 5", list.first())
        assertEquals(1, list.count { it.equals("query 5", ignoreCase = true) })
        assertFalse(list.contains("query 1"))
        assertEquals(list, RecentSearches(store, "search.recent.1").list())
        assertTrue("another profile's list is its own", RecentSearches(store, "search.recent.2").list().isEmpty())
    }

    @Test
    fun recentSearchesIgnoreBlanksAndSurviveBadStorage() {
        val store = MapStore()
        val recents = RecentSearches(store, "k")
        assertTrue(recents.add("   ").isEmpty())
        store.values["k"] = "not json"
        assertTrue(recents.list().isEmpty())
        recents.add("dune")
        assertEquals(emptyList<String>(), recents.clear())
    }

    /* ---------- Settings (settings.js options) ---------- */

    @Test
    fun aRowsMenuOffersTheDesktopsChoicesInItsOrder() {
        assertEquals(listOf("Auto", "Original", "4K (2160p)", "1080p", "720p", "480p"), SettingsOptions.QUALITY.map { it.label })
        assertEquals(listOf("Only for foreign audio", "Always", "Forced only", "Off"), SettingsOptions.SUBTITLE_MODE.map { it.label })
    }

    @Test
    fun aLanguageRowsMenuOffersNoneFirstThenTheDesktopsListByName() {
        val choices = SettingsOptions.languageChoices("Original language")
        assertEquals(null to "Original language", choices.first())
        assertEquals("eng" to "English", choices[1])
        assertEquals("tur" to "Turkish", choices.last())
        assertEquals(SettingsOptions.LANGUAGES.size + 1, choices.size)
    }

    @Test
    fun languagesAreNamedFromTheServersCodes() {
        assertEquals("German", SettingsOptions.languageName("ger", "Original language"))
        assertEquals("French", SettingsOptions.languageName("fre", "Original language"))
        assertEquals("Chinese", SettingsOptions.languageName("chi", "Original language"))
        assertEquals("Dutch", SettingsOptions.languageName("dut", "Original language"))
        assertEquals("English", SettingsOptions.languageName("eng", "Original language"))
        assertEquals("Same as audio", SettingsOptions.languageName(null, "Same as audio"))
        assertEquals("qaa", SettingsOptions.languageName("qaa", "x"))
        assertTrue("every offered language has a name", SettingsOptions.LANGUAGES.all { SettingsOptions.languageName(it, "") != it })
    }

    @Test
    fun aServerPreferenceChangeCarriesOnlyThatMember() {
        assertEquals("""{"autoplayNext":false}""", SettingsOptions.preferenceChange("autoplayNext", false).toString())
        assertEquals("""{"subtitleMode":"forced"}""", SettingsOptions.preferenceChange("subtitleMode", "forced").toString())
        assertEquals("a cleared language is sent as null", """{"audioLanguage":null}""", SettingsOptions.preferenceChange("audioLanguage", null).toString())
    }

    @Test
    fun deviceSettingsPersistAndRejectUnknownValues() {
        val store = MapStore()
        val settings = SettingsStore(store)
        assertEquals(DeviceSettings(), settings.load())
        settings.save(DeviceSettings(quality = "720", subtitleSize = "xlarge", subtitleBackground = "box", subtitleColor = "yellow", reduceMotion = true))
        assertEquals(DeviceSettings("720", "xlarge", "box", "yellow", true), settings.load())
        store.values["settings.quality"] = "8k"
        assertEquals("auto", settings.load().quality)
    }

    @Test
    fun navigationSoundsAreOnUntilTurnedOffAndKeptOnTheTv() {
        val store = MapStore()
        val settings = SettingsStore(store)
        assertEquals("on by default", true, settings.load().navigationSounds)
        settings.save(DeviceSettings(navigationSounds = false))
        assertEquals("kept", false, settings.load().navigationSounds)
        store.values["settings.navigationSounds"] = "maybe"
        assertEquals("anything but false: on", true, settings.load().navigationSounds)
    }

    @Test
    fun theVisualizerIsFluidUntilChangedAndKeptOnTheTv() {
        val store = MapStore()
        val settings = SettingsStore(store)
        assertEquals("Fluid by default", "fluid", settings.load().musicVisual)
        settings.save(DeviceSettings(musicVisual = "silk"))
        assertEquals("kept", "silk", settings.load().musicVisual)
        settings.save(DeviceSettings(musicVisual = "off"))
        assertEquals("Off kept", "off", settings.load().musicVisual)
        store.values["settings.musicVisual"] = "lava"
        assertEquals("an unknown style: Fluid", "fluid", settings.load().musicVisual)
        assertEquals("its menu: the styles, then Off", listOf("Fluid", "Cover dust", "Silk", "Ambient cover", "Off"), SettingsOptions.MUSIC_VISUAL.map { it.label })
    }

    @Test
    fun theTextSizeIsKeptOnTheTvAndScalesEveryWordButTheSubtitles() {
        val store = MapStore()
        val settings = SettingsStore(store)
        assertEquals("Medium by default", "medium", settings.load().textSize)
        settings.save(DeviceSettings(textSize = "large"))
        assertEquals("kept", "large", settings.load().textSize)
        store.values["settings.textSize"] = "huge"
        assertEquals("an unknown size: the default", "medium", settings.load().textSize)
        assertEquals("Small: the sizes as designed", 1f, SettingsOptions.textScale("small"))
        assertEquals("Medium: an eighth larger", 1.125f, SettingsOptions.textScale("medium"))
        assertEquals("Large: a quarter larger", 1.25f, SettingsOptions.textScale("large"))
        assertEquals("its menu: Small, Medium, Large", listOf("Small", "Medium", "Large"), SettingsOptions.TEXT_SIZE.map { it.label })
        // The subtitles are set in pixels from the picture's height, whatever the text size.
        val cue = SubtitleStyle.player(DeviceSettings(textSize = "large"), 1080f)
        assertEquals(SubtitleStyle.player(DeviceSettings(textSize = "small"), 1080f), cue)
    }

    @Test
    fun everySubtitleSizeHasRoomForItsLinesAtTheDesktopsLineHeight() {
        for (size in listOf("small", "medium", "large", "xlarge")) {
            val settings = DeviceSettings(subtitleSize = size)
            val player = SubtitleStyle.player(settings, 1080f)
            val preview = SubtitleStyle.preview(settings, 23f)
            assertTrue("$size: player lines don't overlap", player.lineHeightPx >= player.fontPx * 1.3f - 0.001f)
            assertTrue("$size: preview lines don't overlap", preview.lineHeightPx >= preview.fontPx * 1.3f - 0.001f)
        }
        assertEquals("xlarge is 5.9 % of the picture (player.css:639)", 1080f * 0.059f, SubtitleStyle.player(DeviceSettings(subtitleSize = "xlarge"), 1080f).fontPx, 0.01f)
        assertEquals("the preview's xlarge is 2.1 rem (settings.css:116)", 23f * 2.1f, SubtitleStyle.preview(DeviceSettings(subtitleSize = "xlarge"), 23f).fontPx, 0.01f)
        val sizes = listOf("small", "medium", "large", "xlarge").map { SubtitleStyle.player(DeviceSettings(subtitleSize = it), 1080f).fontPx }
        assertEquals(sizes.sorted(), sizes)
    }

    @Test
    fun thePlayerAndThePreviewShareOneCueStyle() {
        for (background in listOf("none", "shadow", "box")) for (color in listOf("white", "yellow")) {
            val settings = DeviceSettings(subtitleSize = "large", subtitleBackground = background, subtitleColor = color)
            val player = SubtitleStyle.player(settings, 1000f)
            val preview = SubtitleStyle.preview(settings, 23f)
            assertEquals(SubtitleStyle.cue(settings, player.fontPx), player)
            assertEquals(SubtitleStyle.cue(settings, preview.fontPx), preview)
            assertEquals("same look apart from the size", player.copy(fontPx = 1f, lineHeightPx = 1f, padHPx = 1f, padVPx = 1f, radiusPx = 1f),
                preview.copy(fontPx = 1f, lineHeightPx = 1f, padHPx = 1f, padVPx = 1f, radiusPx = 1f))
        }
        val box = SubtitleStyle.cue(DeviceSettings(subtitleBackground = "box", subtitleColor = "yellow"), 40f)
        assertEquals(0xBD000000L, box.background)
        assertEquals(0xFFFFE14DL, box.text)
        assertFalse(box.shadow)
        assertTrue(SubtitleStyle.cue(DeviceSettings(), 40f).shadow)
        assertTrue(SubtitleStyle.cue(DeviceSettings(subtitleBackground = "none"), 40f).edge)
    }

    @Test
    fun theDefaultQualityGoesWithEverySession() {
        assertEquals("720", SettingsOptions.sessionQuality(DeviceSettings(quality = "720")))
        assertEquals("auto", SettingsOptions.sessionQuality(DeviceSettings()))
    }
}
