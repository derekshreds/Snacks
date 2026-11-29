package com.snacks.player.tv.auth

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * Device storage. The refresh token is sealed with an AES-256-GCM key that lives in the Android Keystore (it never
 * leaves it); everything else here (server address, profile list) is not secret. A value that no longer decrypts
 * (key lost after a restore, tampering) reads as absent: the device is simply signed out. Nothing here is logged.
 */
class TokenVault(context: Context) : DeviceStore {

    private val prefs = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE)

    /** Seals and stores [value]; a Keystore failure is reported as an [com.snacks.player.tv.api.ApiException], never a crash. */
    override fun putSecret(name: String, value: String?) {
        if (value == null) {
            prefs.edit().remove(name).apply()
            return
        }
        val sealed = try {
            seal(value)
        } catch (error: Exception) {
            throw com.snacks.player.tv.api.ApiException(0, "storage", "This TV couldn't store the sign-in securely. Try again.")
        }
        prefs.edit().putString(name, sealed).apply()
    }

    override fun secret(name: String): String? {
        val stored = prefs.getString(name, null) ?: return null
        val opened = open(stored)
        if (opened == null) prefs.edit().remove(name).apply()
        return opened
    }

    override fun putString(name: String, value: String?) {
        prefs.edit().apply { if (value == null) remove(name) else putString(name, value) }.apply()
    }

    override fun string(name: String): String? = prefs.getString(name, null)

    override fun putInt(name: String, value: Int?) {
        prefs.edit().apply { if (value == null) remove(name) else putInt(name, value) }.apply()
    }

    override fun int(name: String): Int? = if (prefs.contains(name)) prefs.getInt(name, 0) else null

    fun putBoolean(name: String, value: Boolean) {
        prefs.edit().putBoolean(name, value).apply()
    }

    fun boolean(name: String): Boolean = prefs.getBoolean(name, false)

    fun clear() {
        prefs.edit().clear().apply()
    }

    private fun key(): SecretKey {
        val store = KeyStore.getInstance(KEYSTORE).apply { load(null) }
        (store.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, KEYSTORE)
        generator.init(
            KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build(),
        )
        return generator.generateKey()
    }

    private fun seal(plain: String): String {
        val cipher = Cipher.getInstance(TRANSFORMATION)
        cipher.init(Cipher.ENCRYPT_MODE, key())
        val sealed = cipher.doFinal(plain.toByteArray(Charsets.UTF_8))
        return Base64.encodeToString(cipher.iv, Base64.NO_WRAP) + ":" + Base64.encodeToString(sealed, Base64.NO_WRAP)
    }

    private fun open(stored: String): String? = try {
        val parts = stored.split(':')
        if (parts.size != 2) {
            null
        } else {
            val iv = Base64.decode(parts[0], Base64.NO_WRAP)
            val sealed = Base64.decode(parts[1], Base64.NO_WRAP)
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, iv))
            String(cipher.doFinal(sealed), Charsets.UTF_8)
        }
    } catch (error: Exception) {
        null
    }

    private companion object {
        const val PREFS = "snacks_device"
        const val KEYSTORE = "AndroidKeyStore"
        const val ALIAS = "snacks.refresh-token"
        const val TRANSFORMATION = "AES/GCM/NoPadding"
    }
}
