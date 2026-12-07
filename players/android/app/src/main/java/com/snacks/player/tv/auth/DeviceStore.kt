package com.snacks.player.tv.auth

import android.content.Context
import android.os.Build
import android.provider.Settings
import com.snacks.player.tv.BuildConfig

/** Where the device keeps its sign-in: [TokenVault] on the TV (Keystore-sealed secrets), a map in tests. */
interface DeviceStore {
    fun putSecret(name: String, value: String?)
    fun secret(name: String): String?
    fun putString(name: String, value: String?)
    fun string(name: String): String?
    fun putInt(name: String, value: Int?)
    fun int(name: String): Int?
}

/**
 * How this TV names itself to the server (free text the administrator sees: ≤ 128 and ≤ 32 characters) and the app to
 * the viewer: by the device it runs on, not the build (both builds are one app; the Fire TV APK on a Shield is a
 * Shield). An Amazon device is a Fire TV; every other is an Android TV (Google TV included). Pure past [name]: tested.
 */
object DeviceIdentity {
    fun name(context: Context): String {
        val named = runCatching { Settings.Global.getString(context.contentResolver, "device_name") }.getOrNull()
        return AccessRules.clip(named?.takeIf { it.isNotBlank() } ?: fallbackName(Build.MANUFACTURER, Build.MODEL), 128)
    }

    /**
     * The name when none is set on the TV: "Fire TV <model>" on a Fire TV (its model is a code, AFTDCT31), else maker and
     * model ("NVIDIA SHIELD Android TV"; "Google TV Streamer", whose model already names its maker). Never blank.
     */
    fun fallbackName(manufacturer: String?, model: String?): String {
        val maker = manufacturer.orEmpty().trim()
        val device = model.orEmpty().trim()
        val name = when {
            isFireTv(maker) -> "Fire TV $device"
            device.startsWith(maker, ignoreCase = true) -> device
            else -> "$maker $device"
        }.trim()
        return name.ifEmpty { if (isFireTv(maker)) "Fire TV" else "Android TV" }
    }

    fun platform(manufacturer: String? = Build.MANUFACTURER): String = if (isFireTv(manufacturer)) "firetv" else "androidtv"

    /** The app's name in Settings › About. */
    fun productName(manufacturer: String? = Build.MANUFACTURER): String =
        if (isFireTv(manufacturer)) "Snacks for Fire TV" else "Snacks for Android TV"

    /** The TV's system in Settings › About, before its Android version. */
    fun osName(manufacturer: String? = Build.MANUFACTURER): String = if (isFireTv(manufacturer)) "Fire OS" else "Android TV"

    /** The player's User-Agent on every request to the server. */
    fun userAgent(manufacturer: String? = Build.MANUFACTURER): String =
        (if (isFireTv(manufacturer)) "SnacksPlayer-FireTV/" else "SnacksPlayer-AndroidTV/") + BuildConfig.VERSION_NAME

    private fun isFireTv(manufacturer: String?): Boolean = manufacturer.equals("Amazon", ignoreCase = true)
}
