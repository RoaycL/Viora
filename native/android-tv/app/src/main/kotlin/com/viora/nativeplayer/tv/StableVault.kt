package com.viora.nativeplayer.tv

import android.content.Context
import android.util.Base64
import android.util.Log
import java.io.File
import java.security.KeyStore
import java.security.spec.MGF1ParameterSpec
import javax.crypto.Cipher
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.OAEPParameterSpec
import javax.crypto.spec.PSource

/**
 * What the stable (Flutter) app keeps in its credential store. The takeover package has the same
 * application ID and certificate, so to Android it is the same app: it still has the stable app's
 * key in the Keystore. flutter_secure_storage 10 and later lays it out like this: an RSA key pair in the
 * Keystore wraps an AES key, and that key seals each value (IV, then AES-GCM), all in Base64 in
 * preferences files. Read only.
 */
internal object StableVault {
    private const val DATA = "FlutterSecureStorage"
    private const val KEYS = "FlutterSecureKeyStorage"
    private const val PREFIX = "VGhpcyBpcyB0aGUgcHJlZml4IGZvciBhIHNlY3VyZSBzdG9yYWdlCg_"
    private const val WRAPPED = "AESVGhpcyBpcyB0aGUga2V5IGZvciBhIHNlY3VyZSBzdG9yYWdlIEFFUyBLZXkK"
    private const val IV_BYTES = 12

    /** The entries that can be opened; empty when there is no store or its key is gone. */
    fun read(context: Context): Map<String, String> {
        // Asking for a preferences file that is not there would make an empty one later.
        if (!File(context.dataDir, "shared_prefs/$DATA.xml").isFile) return emptyMap()
        val sealed = context.getSharedPreferences(DATA, Context.MODE_PRIVATE).all
            .filter { (key, value) -> key.startsWith(PREFIX) && value is String }
        if (sealed.isEmpty()) return emptyMap()
        val key = try {
            unwrap(context) ?: return emptyMap()
        } catch (failure: Exception) {
            Log.w("VioraEngine", "stable vault: no key (${failure.javaClass.simpleName})")
            return emptyMap()
        }
        val opened = HashMap<String, String>()
        for ((name, value) in sealed) {
            try {
                opened[name.removePrefix(PREFIX)] = open(key, Base64.decode(value as String, Base64.DEFAULT))
            } catch (failure: Exception) {
                Log.w("VioraEngine", "stable vault: an entry can't be read (${failure.javaClass.simpleName})")
            }
        }
        return opened
    }

    private fun unwrap(context: Context): SecretKey? {
        val wrapped = context.getSharedPreferences(KEYS, Context.MODE_PRIVATE).getString(WRAPPED, null) ?: return null
        val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        val own = store.getKey("${context.packageName}.FlutterSecureStoragePluginKeyOAEP", null) ?: return null
        val cipher = Cipher.getInstance("RSA/ECB/OAEPPadding", "AndroidKeyStoreBCWorkaround")
        cipher.init(Cipher.UNWRAP_MODE, own, OAEPParameterSpec("SHA-256", "MGF1", MGF1ParameterSpec.SHA1, PSource.PSpecified.DEFAULT))
        return cipher.unwrap(Base64.decode(wrapped, Base64.DEFAULT), "AES", Cipher.SECRET_KEY) as SecretKey
    }

    internal fun open(key: SecretKey, bytes: ByteArray): String {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, bytes, 0, IV_BYTES))
        return String(cipher.doFinal(bytes, IV_BYTES, bytes.size - IV_BYTES), Charsets.UTF_8)
    }
}
