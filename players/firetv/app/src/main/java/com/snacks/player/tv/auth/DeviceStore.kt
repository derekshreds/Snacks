package com.snacks.player.tv.auth

import android.content.Context
import android.os.Build
import android.provider.Settings

/** Where the device keeps its sign-in: [TokenVault] on the TV (Keystore-sealed secrets), a map in tests. */
interface DeviceStore {
    fun putSecret(name: String, value: String?)
    fun secret(name: String): String?
    fun putString(name: String, value: String?)
    fun string(name: String): String?
    fun putInt(name: String, value: Int?)
    fun int(name: String): Int?
}

/** How this TV names itself to the server (free text the administrator sees: ≤ 128 and ≤ 32 characters). */
object DeviceIdentity {
    fun name(context: Context): String {
        val named = runCatching { Settings.Global.getString(context.contentResolver, "device_name") }.getOrNull()
        return AccessRules.clip(named?.takeIf { it.isNotBlank() } ?: "Fire TV ${Build.MODEL}", 128)
    }

    fun platform(): String = if (Build.MANUFACTURER.equals("Amazon", ignoreCase = true)) "firetv" else "androidtv"
}
