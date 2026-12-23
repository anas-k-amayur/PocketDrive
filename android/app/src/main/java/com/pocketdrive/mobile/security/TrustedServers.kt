package com.pocketdrive.mobile.security

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import org.json.JSONObject
import java.io.IOException
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

data class TrustedServer(
    val fingerprint: String,
    val address: String,
    val token: String,
    val id: String = "",
    val name: String = "PocketDrive",
    val endpoints: List<String> = listOf(address),
    val deviceId: String = "",
)

class TrustedServers(context: Context) {
    private val preferences = context.getSharedPreferences("trusted_servers", Context.MODE_PRIVATE)

    fun last(): TrustedServer? = preferences.getString("last", null)?.let(::load)

    fun load(fingerprint: String): TrustedServer? {
        val encoded = preferences.getString("server.$fingerprint", null) ?: return null
        val record = JSONObject(encoded)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        val iv = Base64.decode(record.getString("iv"), Base64.NO_WRAP)
        cipher.init(Cipher.DECRYPT_MODE, key(false), GCMParameterSpec(128, iv))
        cipher.updateAAD(fingerprint.toByteArray(Charsets.UTF_8))
        val ciphertext = Base64.decode(record.getString("token"), Base64.NO_WRAP)
        val token = cipher.doFinal(ciphertext).toString(Charsets.UTF_8)
        val address = record.getString("address")
        val endpoints = record.optJSONArray("endpoints")?.let { array ->
            List(array.length()) { array.getString(it) }
        }.orEmpty().ifEmpty { listOf(address) }
        return TrustedServer(fingerprint, address, token, record.optString("id"),
            record.optString("name", "PocketDrive"), endpoints, record.optString("deviceId"))
    }

    fun save(server: TrustedServer) {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, key(true))
        cipher.updateAAD(server.fingerprint.toByteArray(Charsets.UTF_8))
        val token = cipher.doFinal(server.token.toByteArray(Charsets.UTF_8))
        val record = JSONObject().put("address", server.address)
            .put("id", server.id).put("name", server.name).put("deviceId", server.deviceId)
            .put("endpoints", org.json.JSONArray(server.endpoints))
            .put("iv", Base64.encodeToString(cipher.iv, Base64.NO_WRAP))
            .put("token", Base64.encodeToString(token, Base64.NO_WRAP))
        val written = preferences.edit().putString("server.${server.fingerprint}", record.toString())
            .putString("last", server.fingerprint).commit()
        if (!written) throw IOException("Android could not save this pairing.")
    }

    fun forget(fingerprint: String) {
        val edit = preferences.edit().remove("server.$fingerprint")
        if (preferences.getString("last", null) == fingerprint) edit.remove("last")
        if (!edit.commit()) throw IOException("Android could not remove this pairing.")
    }

    private fun key(create: Boolean): SecretKey {
        val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (store.getKey(KEY_ALIAS, null) as? SecretKey)?.let { return it }
        if (!create) throw IOException("The saved Android pairing key is unavailable. Pair again.")
        return KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore").apply {
            init(KeyGenParameterSpec.Builder(
                KEY_ALIAS,
                KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT,
            ).setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build())
        }.generateKey()
    }

    companion object {
        private const val KEY_ALIAS = "pocketdrive.phase0.trusted-servers"
    }
}
