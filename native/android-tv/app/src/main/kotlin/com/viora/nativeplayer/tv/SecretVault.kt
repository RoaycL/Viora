package com.viora.nativeplayer.tv

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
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

    /** For sync, migrations and saves, an unreadable value must never look absent. */
    fun read(key: String): String? = get(key)

    fun putAll(values: Map<String, String?>) {
        for ((key, value) in values) put(key, value)
    }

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
 * Never rotate the key or delete an entry because a read failed.
 */
internal class KeystoreVault(context: Context) : SecretVault {
    private val prefs = context.getSharedPreferences("engine_vault", Context.MODE_PRIVATE)

    private fun key(create: Boolean): SecretKey {
        val store = KeyStore.getInstance(KEYSTORE).apply { load(null) }
        (store.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        check(create && !store.containsAlias(ALIAS)) { "keystore unavailable" }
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

    private inline fun <T> checked(stage: String, action: () -> T): T = try {
        action()
    } catch (failure: Exception) {
        AppLog.write("operation=vault stage=$stage outcome=failed errorCode=${failure.javaClass.simpleName}")
        throw FormException("无法读写设备密钥库，请解锁设备后重试")
    }

    // Optional UI fields can still render when the device is locked.
    override fun get(key: String): String? = try { read(key) } catch (_: FormException) { null }

    @Synchronized
    override fun read(key: String): String? = checked("read") {
        val sealed = prefs.getString(key, null) ?: return@checked null
        val bytes = Base64.decode(sealed, Base64.NO_WRAP)
        val cipher = Cipher.getInstance(TRANSFORMATION)
        cipher.init(Cipher.DECRYPT_MODE, key(create = false), GCMParameterSpec(128, bytes, 0, IV_BYTES))
        String(cipher.doFinal(bytes, IV_BYTES, bytes.size - IV_BYTES), Charsets.UTF_8)
    }

    override fun put(key: String, value: String?) = putAll(mapOf(key to value))

    @Synchronized
    override fun putAll(values: Map<String, String?>) {
        if (values.isEmpty()) return
        checked("save") {
            val before = values.keys.associateWith { prefs.getString(it, null) }
            val editor = prefs.edit()
            val secret by lazy { key(create = true) }
            for ((name, value) in values) {
                if (value.isNullOrEmpty()) {
                    editor.remove(name)
                    continue
                }
                val cipher = Cipher.getInstance(TRANSFORMATION)
                cipher.init(Cipher.ENCRYPT_MODE, secret)
                val iv = cipher.iv
                check(iv.size == IV_BYTES)
                val sealed = iv + cipher.doFinal(value.toByteArray(Charsets.UTF_8))
                editor.putString(name, Base64.encodeToString(sealed, Base64.NO_WRAP))
            }
            // commit() can fail after updating the in-process preferences. Restore
            // their old view too, or a retry could acknowledge an unsaved value.
            if (!editor.commit()) {
                val rollback = prefs.edit()
                for ((name, old) in before) rollback.putString(name, old)
                if (!rollback.commit()) AppLog.write("operation=vault stage=rollback outcome=failed")
                error("preferences commit failed")
            }
        }
    }

    @Synchronized
    override fun keys(): Set<String> = checked("keys") { prefs.all.keys.toSet() }

    private companion object {
        const val KEYSTORE = "AndroidKeyStore"
        const val ALIAS = "viora_engine_vault"
        const val TRANSFORMATION = "AES/GCM/NoPadding"
        const val IV_BYTES = 12
    }
}
