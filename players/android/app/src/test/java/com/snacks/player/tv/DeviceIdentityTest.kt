package com.snacks.player.tv

import com.snacks.player.tv.auth.DeviceIdentity
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.RuntimeEnvironment

/**
 * How the app names itself and the TV it runs on: as a Fire TV on an Amazon device, as an Android TV on every other, in
 * either build (the Fire TV APK sideloaded on a Shield is still a Shield).
 */
class DeviceIdentityTest {

    @Test
    fun anAmazonDeviceIsAFireTvAndEveryOtherAnAndroidTv() {
        assertEquals("firetv", DeviceIdentity.platform("Amazon"))
        assertEquals("firetv", DeviceIdentity.platform("amazon"))
        assertEquals("androidtv", DeviceIdentity.platform("NVIDIA"))
        assertEquals("androidtv", DeviceIdentity.platform("Google"))
        assertEquals("androidtv", DeviceIdentity.platform(null))

        assertEquals("Snacks for Fire TV", DeviceIdentity.productName("Amazon"))
        assertEquals("Snacks for Android TV", DeviceIdentity.productName("NVIDIA"))
        assertEquals("Fire OS", DeviceIdentity.osName("Amazon"))
        assertEquals("Android TV", DeviceIdentity.osName("Sony"))
    }

    @Test
    fun thePlayerIdentifiesItsBuildToTheServerByDevice() {
        assertEquals("SnacksPlayer-FireTV/${BuildConfig.VERSION_NAME}", DeviceIdentity.userAgent("Amazon"))
        assertEquals("SnacksPlayer-AndroidTV/${BuildConfig.VERSION_NAME}", DeviceIdentity.userAgent("NVIDIA"))
    }

    @Test
    fun aTvWithNoNameSetIsNamedByItsMakerAndModel() {
        // A Fire TV's model is a code (AFTDCT31): it keeps "Fire TV" before it, as before.
        assertEquals("Fire TV AFTDCT31", DeviceIdentity.fallbackName("Amazon", "AFTDCT31"))
        // Any other: maker and model, never "Fire TV".
        assertEquals("NVIDIA SHIELD Android TV", DeviceIdentity.fallbackName("NVIDIA", "SHIELD Android TV"))
        assertEquals("Google Chromecast", DeviceIdentity.fallbackName("Google", "Chromecast"))
        // A model that already names its maker is not named twice.
        assertEquals("Google TV Streamer", DeviceIdentity.fallbackName("Google", "Google TV Streamer"))
        // Nothing to go on: still a name the server accepts (never blank).
        assertEquals("Fire TV", DeviceIdentity.fallbackName("Amazon", ""))
        assertEquals("Android TV", DeviceIdentity.fallbackName("", ""))
        assertEquals("Android TV", DeviceIdentity.fallbackName(null, null))
        assertEquals("Sony", DeviceIdentity.fallbackName("Sony", "  "))
    }
}

/**
 * The two builds of one app (players/android's flavors): the same code, package and version, differing only in
 * src/androidtv. The Fire TV build declares no banner (Fire OS would squeeze it into the square tile); the Android TV
 * build declares one (its launchers draw the tile from it), and has Android 13+ deliver Back to the views as Fire OS
 * does (the tests run as Android 14, robolectric.properties).
 */
@RunWith(RobolectricTestRunner::class)
class BuildFlavorTest {

    private val app get() = RuntimeEnvironment.getApplication()

    /** The banner drawable, looked up by name: only the Android TV build has one. */
    private fun bannerResource(): Int = app.resources.getIdentifier("banner", "drawable", app.packageName)

    /**
     * The variant's merged manifest, as AGP hands it to Robolectric (test_config.properties). Robolectric's own manifest parsing
     * leaves out Android 13's enableOnBackInvokedCallback, so the opt-in is read from the file the APK is built with.
     */
    private fun mergedManifest(): String {
        val props = java.util.Properties()
        javaClass.classLoader!!.getResourceAsStream("com/android/tools/test_config.properties")!!.use { props.load(it) }
        return java.io.File(props.getProperty("android_merged_manifest")).readText()
    }

    /** The manifest's Android 13+ Back opt-in ("true", "false", or null when it names none); its comments (which quote it) left out. */
    private fun backOptIn(): String? {
        val elements = mergedManifest().replace(Regex("<!--.*?-->", RegexOption.DOT_MATCHES_ALL), "")
        return Regex("""android:enableOnBackInvokedCallback="(true|false)"""").findAll(elements).map { it.groupValues[1] }.distinct().singleOrNull()
    }

    @Test
    fun bothBuildsAreTheSameApp() {
        assertEquals("com.snacks.player.tv", app.packageName)
        assertTrue(BuildConfig.FLAVOR, BuildConfig.FLAVOR == "firetv" || BuildConfig.FLAVOR == "androidtv")
    }

    @Test
    fun onlyTheAndroidTvBuildDeclaresALauncherBanner() {
        if (BuildConfig.FLAVOR == "androidtv") {
            assertNotEquals("the Android TV build has a banner", 0, bannerResource())
            assertEquals("and declares it", bannerResource(), app.applicationInfo.banner)
        } else {
            assertEquals("the Fire TV build has no banner", 0, bannerResource())
            assertEquals("and declares none", 0, app.applicationInfo.banner)
        }
    }

    @Test
    fun onAndroid13AndLaterTheAndroidTvBuildGetsBackAsAFireTvDoes() {
        // The Fire TV build keeps src/main's opt-in (Fire OS never reads it); the Android TV build opts out, so Android 13+
        // delivers Back to the views (MainActivity.dispatchKeyEvent) as Fire OS does.
        assertEquals(if (BuildConfig.FLAVOR == "androidtv") "false" else "true", backOptIn())
        assertTrue("the merged manifest is the app's", mergedManifest().contains("com.snacks.player.tv.MainActivity"))
    }
}
