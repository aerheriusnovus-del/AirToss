package com.airtoss.android.security

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import android.util.Log
import com.airtoss.android.model.LanPairedClient
import com.airtoss.android.model.LanSavedPeer
import org.json.JSONArray
import org.json.JSONObject
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

internal object LanCredentialCodec {
    fun mergeClients(existing: List<LanPairedClient>, client: LanPairedClient): List<LanPairedClient> =
        existing.filterNot { it.clientId.equals(client.clientId, ignoreCase = true) } + client

    fun mergePeers(existing: List<LanSavedPeer>, peer: LanSavedPeer): List<LanSavedPeer> =
        existing.filterNot { it.deviceId.equals(peer.deviceId, ignoreCase = true) } + peer

    fun encodeClients(clients: List<LanPairedClient>): String {
        val arr = JSONArray()
        for (it in clients) {
            arr.put(
                JSONObject()
                    .put("client_id", it.clientId)
                    .put("name", it.name)
                    .put("platform", it.platform)
                    .put("token_hash_hex", it.tokenHashHex)
            )
        }
        return arr.toString()
    }

    fun decodeClients(raw: String): List<LanPairedClient>? {
        return try {
            val arr = JSONArray(raw)
            val result = ArrayList<LanPairedClient>(arr.length())
            for (i in 0 until arr.length()) {
                val o = arr.getJSONObject(i)
                val clientId = o.opt("client_id") as? String ?: return null
                val tokenHash = o.opt("token_hash_hex") as? String ?: return null
                if (clientId.isEmpty() || tokenHash.isEmpty()) return null
                result.add(
                    LanPairedClient(
                        clientId = clientId,
                        name = (o.opt("name") as? String)?.ifBlank { null } ?: "AirToss 设备",
                        platform = (o.opt("platform") as? String)?.ifBlank { null } ?: "unknown",
                        tokenHashHex = tokenHash
                    )
                )
            }
            result
        } catch (_: Exception) {
            null
        }
    }

    fun encodePeers(peers: List<LanSavedPeer>): String {
        val arr = JSONArray()
        for (it in peers) {
            arr.put(
                JSONObject()
                    .put("device_id", it.deviceId)
                    .put("name", it.name)
                    .put("platform", it.platform)
                    .put("host", it.host)
                    .put("port", it.port)
                    .put("token", it.token)
            )
        }
        return arr.toString()
    }

    fun decodePeers(raw: String): List<LanSavedPeer>? {
        return try {
            val arr = JSONArray(raw)
            val result = ArrayList<LanSavedPeer>(arr.length())
            for (i in 0 until arr.length()) {
                val o = arr.getJSONObject(i)
                val deviceId = o.opt("device_id") as? String ?: return null
                val host = o.opt("host") as? String ?: return null
                val token = o.opt("token") as? String ?: return null
                if (deviceId.isEmpty() || token.isEmpty()) return null
                val port = o.optInt("port", 47892)
                result.add(
                    LanSavedPeer(
                        deviceId = deviceId,
                        name = (o.opt("name") as? String)?.ifBlank { null } ?: "AirToss",
                        platform = (o.opt("platform") as? String)?.ifBlank { null } ?: "windows",
                        host = host,
                        port = port,
                        token = token
                    )
                )
            }
            result
        } catch (_: Exception) {
            null
        }
    }
}

internal object EncryptedStringCodec {
    const val PREFIX = "enc:"

    sealed interface ReadPlan {
        data class Decrypted(val value: String) : ReadPlan
        data class MigratePlaintext(val value: String) : ReadPlan
        data object CreateNew : ReadPlan
        data object UnreadableEncrypted : ReadPlan
    }

    fun planRead(stored: String?, decrypt: (String) -> String?): ReadPlan {
        if (stored == null) return ReadPlan.CreateNew
        if (stored.startsWith(PREFIX)) {
            val decrypted = decrypt(stored.substring(PREFIX.length))
            return if (decrypted != null) ReadPlan.Decrypted(decrypted) else ReadPlan.UnreadableEncrypted
        }
        return ReadPlan.MigratePlaintext(stored)
    }

    fun encode(plain: String, encrypt: (String) -> String): String = PREFIX + encrypt(plain)
}

class CredentialStore(context: Context) {
    private val prefs = context.getSharedPreferences("airtoss_secure_store", Context.MODE_PRIVATE)
    private val keyAlias = "airtoss_master_aes_gcm"
    private val masterKeyLock = Any()

    private fun masterKey(): SecretKey = synchronized(masterKeyLock) {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        val existing = ks.getKey(keyAlias, null) as? SecretKey
        if (existing != null) return@synchronized existing
        val gen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        gen.init(
            KeyGenParameterSpec.Builder(
                keyAlias,
                KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT
            )
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build()
        )
        gen.generateKey()
    }

    private fun encrypt(plain: String): String {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, masterKey())
        val iv = cipher.iv
        val ct = cipher.doFinal(plain.toByteArray(Charsets.UTF_8))
        return Base64.encodeToString(iv, Base64.NO_WRAP) + ":" + Base64.encodeToString(ct, Base64.NO_WRAP)
    }

    private fun decrypt(encoded: String): String? {
        return try {
            val parts = encoded.split(":", limit = 2)
            if (parts.size != 2) return null
            val iv = Base64.decode(parts[0], Base64.NO_WRAP)
            val ct = Base64.decode(parts[1], Base64.NO_WRAP)
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, masterKey(), GCMParameterSpec(128, iv))
            String(cipher.doFinal(ct), Charsets.UTF_8)
        } catch (_: Exception) {
            null
        }
    }

    fun saveHomePodCredentials(deviceId: String, credentialsJson: String) {
        val key = "hp_${deviceId.replace(":", "").lowercase()}"
        prefs.edit().putString(key, encrypt(credentialsJson)).apply()
    }

    fun loadHomePodCredentials(deviceId: String): String? {
        val key = "hp_${deviceId.replace(":", "").lowercase()}"
        val enc = prefs.getString(key, null) ?: return null
        return decrypt(enc)
    }

    fun getOrCreateString(key: String, generator: () -> String): String {
        val cur = prefs.getString(key, null)
        if (!cur.isNullOrBlank()) return cur
        val created = generator()
        prefs.edit().putString(key, created).apply()
        return created
    }

    @Synchronized
    fun putEncryptedString(key: String, value: String) {
        prefs.edit().putString(key, EncryptedStringCodec.encode(value) { encrypt(it) }).apply()
    }

    @Synchronized
    fun getOrCreateEncryptedString(key: String, generator: () -> String): String {
        val stored = prefs.getString(key, null)
        return when (val plan = EncryptedStringCodec.planRead(stored) { decrypt(it) }) {
            is EncryptedStringCodec.ReadPlan.Decrypted -> plan.value
            is EncryptedStringCodec.ReadPlan.MigratePlaintext -> {
                val plain = plan.value
                prefs.edit().putString(key, EncryptedStringCodec.encode(plain) { encrypt(it) }).commit()
                plain
            }
            EncryptedStringCodec.ReadPlan.CreateNew -> {
                val created = generator()
                putEncryptedString(key, created)
                created
            }
            EncryptedStringCodec.ReadPlan.UnreadableEncrypted -> {
                throw IllegalStateException("已加密的本地数据暂时无法解密")
            }
        }
    }

    @Synchronized
    fun saveLanClients(clients: List<LanPairedClient>) {
        prefs.edit().putString("lan_clients_enc", encrypt(LanCredentialCodec.encodeClients(clients))).apply()
    }

    @Synchronized
    fun loadLanClients(): List<LanPairedClient> {
        val enc = prefs.getString("lan_clients_enc", null) ?: return emptyList()
        val raw = decrypt(enc)
        if (raw == null) {
            warnLog("Failed to decrypt LAN clients; stored ciphertext preserved")
            return emptyList()
        }
        val decoded = LanCredentialCodec.decodeClients(raw)
        if (decoded == null) {
            warnLog("Failed to parse LAN clients JSON; stored ciphertext preserved")
            return emptyList()
        }
        return decoded
    }

    @Synchronized
    fun upsertLanClient(client: LanPairedClient) {
        val next = LanCredentialCodec.mergeClients(loadLanClients(), client)
        saveLanClients(next)
    }

    @Synchronized
    fun saveLanPeers(peers: List<LanSavedPeer>) {
        prefs.edit().putString("lan_peers_enc", encrypt(LanCredentialCodec.encodePeers(peers))).apply()
    }

    @Synchronized
    fun loadLanPeers(): List<LanSavedPeer> {
        val enc = prefs.getString("lan_peers_enc", null) ?: return emptyList()
        val raw = decrypt(enc)
        if (raw == null) {
            warnLog("Failed to decrypt LAN peers; stored ciphertext preserved")
            return emptyList()
        }
        val decoded = LanCredentialCodec.decodePeers(raw)
        if (decoded == null) {
            warnLog("Failed to parse LAN peers JSON; stored ciphertext preserved")
            return emptyList()
        }
        return decoded
    }

    @Synchronized
    fun upsertLanPeer(peer: LanSavedPeer) {
        val next = LanCredentialCodec.mergePeers(loadLanPeers(), peer)
        saveLanPeers(next)
    }

    private fun warnLog(message: String) {
        try {
            Log.w("CredentialStore", message)
        } catch (_: Throwable) {
        }
    }

    fun putString(key: String, value: String) = prefs.edit().putString(key, value).apply()
    fun getString(key: String, default: String = ""): String = prefs.getString(key, default) ?: default
    fun putBoolean(key: String, value: Boolean) = prefs.edit().putBoolean(key, value).apply()
    fun getBoolean(key: String, default: Boolean): Boolean = prefs.getBoolean(key, default)
    fun putInt(key: String, value: Int) = prefs.edit().putInt(key, value).apply()
    fun getInt(key: String, default: Int): Int = prefs.getInt(key, default)
}
