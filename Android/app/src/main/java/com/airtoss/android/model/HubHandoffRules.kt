package com.airtoss.android.model

import org.json.JSONObject

object HubHandoffRules {
    fun looksLikeConnectingStatus(status: String): Boolean {
        val s = status.lowercase()
        return listOf("正在连接", "连接中", "connecting", "重连", "reconnect", "pairing", "配对中", "starting").any { it in s }
    }

    fun isConfirmedRemotePlaying(json: JSONObject, expectedTargetId: String): Boolean {
        val rid = json.optString("current_receiver_id", "")
        if (rid.isEmpty()) return false
        if (!rid.equals(expectedTargetId, ignoreCase = true) && DeviceIdentity.normalize(rid) != DeviceIdentity.normalize(expectedTargetId)) return false
        val packetsPositive = (if (json.has("packets_sent")) json.optLong("packets_sent", 0L) > 0L else true)
        if (!packetsPositive) return false
        if (json.has("streaming")) {
            return json.optBoolean("streaming", false)
        }
        if (!json.optBoolean("active", false)) return false
        return !looksLikeConnectingStatus(json.optString("status", ""))
    }

    fun findLocalTarget(candidates: List<HomePodDevice>, remoteId: String, remoteName: String): HomePodDevice? {
        return candidates.firstOrNull { it.id == remoteId } ?: candidates.firstOrNull {
            DeviceIdentity.normalize(it.id) == DeviceIdentity.normalize(remoteId)
        } ?: candidates.firstOrNull { it.deviceId.isNotEmpty() && DeviceIdentity.matches(it.deviceId, remoteId) } ?: candidates.firstOrNull {
            remoteName.isNotBlank() && it.name.equals(remoteName, ignoreCase = true)
        }
    }
}
