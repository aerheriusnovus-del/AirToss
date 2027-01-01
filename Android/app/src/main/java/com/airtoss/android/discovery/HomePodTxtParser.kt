package com.airtoss.android.discovery

import com.airtoss.android.model.HomePodDevice
import com.airtoss.android.model.MemberEndpoint

data class RawServiceRecord(
    val instanceName: String,
    val host: String,
    val port: Int,
    val txt: Map<String, String>
)

object HomePodTxtParser {
    private const val BUSY_FLAG_BIT: Long = 1L shl 17

    fun parseFlags(raw: String?): Long {
        if (raw.isNullOrBlank()) return 0L
        val s = raw.trim().lowercase()
        return try {
            if (s.startsWith("0x")) s.substring(2).toLong(16) else s.toLong(16)
        } catch (_: NumberFormatException) {
            0L
        }
    }

    fun isBusy(flags: Long): Boolean = (flags and BUSY_FLAG_BIT) != 0L

    fun isHomePodModel(model: String): Boolean {
        val m = model.lowercase()
        return m.contains("audioaccessory") || m.contains("homepod")
    }

    fun parseCodecs(raw: String?): List<Int> {
        if (raw.isNullOrBlank()) return emptyList()
        return raw.split(',')
            .mapNotNull { it.trim().toIntOrNull()?.takeIf { c -> c in 0..255 } }
            .distinct()
    }

    fun buildDevices(records: Collection<RawServiceRecord>): List<HomePodDevice> {
        val singletons = mutableListOf<HomePodDevice>()
        val groups = linkedMapOf<String, MutableList<Pair<String, Pair<MemberEndpoint, RawServiceRecord>>>>()

        for (rec in records) {
            val txt = rec.txt.mapKeys { it.key.lowercase() }
            val model = txt["model"] ?: txt["am"] ?: ""
            val deviceId = (txt["deviceid"] ?: "").uppercase()
            val flags = parseFlags(txt["flags"] ?: txt["sf"])
            val gid = txt["gid"]?.trim().orEmpty()
            val tsid = txt["tsid"]?.trim().orEmpty()
            val stereoKey = tsid.ifEmpty { gid }
            val groupName = (txt["gpn"] ?: txt["gn"])?.trim().orEmpty()
            val cleanName = rec.instanceName.substringAfter('@').ifBlank { rec.instanceName }
            val id = if (deviceId.isNotEmpty()) deviceId else "${rec.host}:${rec.port}"
            val codecs = parseCodecs(txt["cn"])

            if (stereoKey.isNotEmpty() && deviceId.isNotEmpty()) {
                val endpoint = MemberEndpoint(cleanName, rec.host, rec.port, deviceId)
                groups.getOrPut(stereoKey) { mutableListOf() }
                    .add(groupName.ifBlank { cleanName } to Pair(endpoint, rec))
            }
            singletons.add(
                HomePodDevice(
                    id = id,
                    name = cleanName,
                    host = rec.host,
                    port = rec.port,
                    model = model,
                    deviceId = deviceId,
                    busy = isBusy(flags),
                    isStereo = false,
                    members = listOf(MemberEndpoint(cleanName, rec.host, rec.port, deviceId)),
                    codecs = codecs
                )
            )
        }

        val result = mutableListOf<HomePodDevice>()
        val groupedMemberIds = mutableSetOf<String>()

        for ((key, list) in groups) {
            val distinct = list.distinctBy { it.second.first.deviceId.uppercase() }
            if (distinct.size >= 2) {
                distinct.forEach { groupedMemberIds.add(it.second.first.deviceId.uppercase()) }
                val displayName = distinct.first().first
                val firstRec = distinct.first().second.second
                val firstEndpoint = distinct.first().second.first
                val members = distinct.take(2).map { it.second.first }
                result.add(
                    HomePodDevice(
                        id = "stereo:$key",
                        name = displayName,
                        host = firstEndpoint.host,
                        port = firstEndpoint.port,
                        model = firstRec.txt["model"] ?: firstRec.txt["am"] ?: "",
                        deviceId = firstEndpoint.deviceId,
                        isStereo = true,
                        members = members,
                        groupId = firstRec.txt["gid"]?.trim().orEmpty(),
                        codecs = parseCodecs(firstRec.txt["cn"])
                    )
                )
            }
        }

        for (d in singletons.distinctBy { it.id.uppercase() }) {
            if (d.deviceId.isEmpty() || !groupedMemberIds.contains(d.deviceId.uppercase())) {
                result.add(d)
            }
        }

        return result.sortedWith(
            compareByDescending<HomePodDevice> { isHomeLinkModel(it) || it.isStereo }.thenBy { it.name }
        )
    }

    private fun isHomeLinkModel(d: HomePodDevice): Boolean = isHomePodModel(d.model)
}
