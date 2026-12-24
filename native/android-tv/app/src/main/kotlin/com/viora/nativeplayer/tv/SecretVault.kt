package com.viora.nativeplayer.tv

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import android.util.Log
import java.security.KeyStore
import java.util.concurrent.ConcurrentHashMap
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * Where the app keeps passwords, session tokens and the WebDAV secrets.
 * The engine's SQLite store never holds them.
 */
internal interface SecretVault {
    fun get(key: String): String?

    /** A null or empty value removes the entry. */
    fun put(key: String, value: String?)

    /** Names of the saved entries (never the values). */
    fun keys(): Set<String>
}

/** For tests and as a fallback: gone when the process ends. */
internal class MemoryVault : SecretVault {
    private val values = ConcurrentHashMap<String, String>()
    override fun get(key: String): String? = values[key]
    override fun put(key: String, value: String?) {
        if (value.isNullOrEmpty()) values.remove(key) else values[key] = value
    }
    override fun keys(): Set<String> = values.keys.toSet()
}

/**
 * Android Keystore: an AES-256-GCM key that never leaves the keystore encrypts
 * each value; the ciphertext (IV + data, Base64) sits in private preferences.
 * If the key is gone (e.g. app data restored to another device), the values
 * can't be read and are dropped, and the user signs in again.
 */
internal class KeystoreVault(context: Context) : SecretVault {
    private val prefs = context.getSharedPreferences("engine_vault", Context.MODE_PRIVATE)

    private fun key(): SecretKey {
        val store = KeyStore.getInstance(KEYSTORE).apply { load(null) }
        (store.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        return KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, KEYSTORE).run {
            init(
                KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                    .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                    .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                    .setKeySize(256)
                    .build(),
            )
            generateKey()
        }
    }

    @Synchronized
    override fun get(key: String): String? {
        val sealed = prefs.getString(key, null) ?: return null
        return try {
            val bytes = Base64.decode(sealed, Base64.NO_WRAP)
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, bytes, 0, IV_BYTES))
            String(cipher.doFinal(bytes, IV_BYTES, bytes.size - IV_BYTES), Charsets.UTF_8)
        } catch (failure: Exception) {
            // Never log the value; the key name says which entry was lost.
            Log.w("VioraEngine", "vault: dropping unreadable $key (${failure.javaClass.simpleName})")
            prefs.edit().remove(key).apply()
            null
        }
    }

    @Synchronized
    override fun put(key: String, value: String?) {
        if (value.isNullOrEmpty()) {
            prefs.edit().remove(key).apply()
            return
        }
        try {
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(Cipher.ENCRYPT_MODE, key())
            val iv = cipher.iv
            check(iv.size == IV_BYTES) { "unexpected GCM IV size ${iv.size}" }
            val sealed = iv + cipher.doFinal(value.toByteArray(Charsets.UTF_8))
            prefs.edit().putString(key, Base64.encodeToString(sealed, Base64.NO_WRAP)).apply()
        } catch (failure: Exception) {
            // A keystore that refuses to work only costs the convenience: sign in again next time.
            Log.w("VioraEngine", "vault: could not save $key (${failure.javaClass.simpleName})")
            prefs.edit().remove(key).apply()
        }
    }

    @Synchronized
    override fun keys(): Set<String> = prefs.all.keys.toSet()

    private companion object {
        const val KEYSTORE = "AndroidKeyStore"
        const val ALIAS = "viora_engine_vault"
        const val TRANSFORMATION = "AES/GCM/NoPadding"
        const val IV_BYTES = 12
    }
}
