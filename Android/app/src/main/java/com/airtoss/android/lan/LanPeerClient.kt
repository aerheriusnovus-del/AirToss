package com.airtoss.android.lan

import android.util.Log
import com.airtoss.android.model.LanPeerUi
import com.airtoss.android.model.LanSavedPeer
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.HttpURLConnection
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.MulticastSocket
import java.net.NetworkInterface
import java.net.URL
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean

data class DiscoveredLanPeer(
    val deviceId: String,
    val name: String,
    val platform: String,
    val host: String,
    val port: Int,
    val seenMs: Long
)

/**
 * LAN hub discovery and peer control client.
 *
 * Discovery probes the limited broadcast address, the AirToss multicast group and every usable
 * LAN interface's directed subnet broadcast (for example 192.168.1.255). The directed probes
 * matter when a VPN TUN owns the default route: the limited broadcast is swallowed by the VPN,
 * while a subnet broadcast can still leave through Wi-Fi/Ethernet. While the beacon runs, the
 * probes are repeated every [DISCOVER_INTERVAL_MS] so peers started later are found without a
 * manual refresh.
 */
class LanPeerClient(
    private val localDeviceId: () -> String,
    private val localDeviceName: () -> String,
    private val localServerPort: () -> Int,
    private val onVerifiedEndpoint: ((deviceId: String, host: String, port: Int) -> Unit)? = null,
    private val clockMs: () -> Long = { System.currentTimeMillis() },
    private val allowLoopback: Boolean = true,
    private val stateTtlMs: Long = STATE_TTL_MS
) {
    /**
     * Optional hook so the app can hand over an Android `WifiManager.MulticastLock` without the
     * LAN package depending on Android framework classes. The returned handle's `close()` must
     * release the lock. Example (in AirTossApp, not required for directed broadcast):
     *
     * ```
     * lanPeers.setMulticastLockProvider {
     *     val lock = (getSystemService(WIFI_SERVICE) as WifiManager)
     *         .createMulticastLock("airtoss-lan")
     *         .apply { setReferenceCounted(false); acquire() }
     *     AutoCloseable { lock.release() }
     * }
     * ```
     */
    fun interface MulticastLockProvider {
        fun acquire(): AutoCloseable
    }

    private class BeaconSession(val socket: MulticastSocket, val senderSocket: DatagramSocket) {
        val active = AtomicBoolean(true)
        val sendLock = Any()
        @Volatile var receiver: Thread? = null
        @Volatile var discoverer: Thread? = null
        @Volatile var multicastLock: AutoCloseable? = null
    }

    private val discovered = ConcurrentHashMap<String, DiscoveredLanPeer>()
    private val remoteStates = ConcurrentHashMap<String, CachedRemoteState>()
    private val verifiedEndpoints = ConcurrentHashMap<String, CachedEndpoint>()
    private val httpSucceededOnce = ConcurrentHashMap.newKeySet<String>()
    private val peerErrorStatus = ConcurrentHashMap<String, String>()
    private val lastRediscoverMs = ConcurrentHashMap<String, Long>()
    private val lastNotifiedEndpoint = ConcurrentHashMap<String, Pair<String, Int>>()

    private data class CachedRemoteState(
        val json: JSONObject,
        val verifiedAtMs: Long,
        val host: String,
        val port: Int
    )

    private data class CachedEndpoint(
        val host: String,
        val port: Int,
        val verifiedAtMs: Long
    )
    @Volatile private var session: BeaconSession? = null
    @Volatile private var multicastLockProvider: MulticastLockProvider? = null
    @Volatile private var socketBinder: ((DatagramSocket) -> Unit)? = null

    private val _peers = MutableStateFlow<List<LanPeerUi>>(emptyList())
    val peers: StateFlow<List<LanPeerUi>> = _peers

    /**
     * Optional: acquire a Wi-Fi multicast lock while the beacon runs (some devices drop multicast
     * and broadcast packets without it). Not required when directed broadcast already works.
     */
    fun setMulticastLockProvider(provider: MulticastLockProvider?) {
        multicastLockProvider = provider
    }

    /**
     * Optional: bind the discovery socket to the active Wi-Fi/Ethernet `Network`, for example
     * `lanPeers.setSocketBinder { socket -> wifiNetwork?.bindSocket(socket) }` in AirTossApp.
     * Binding makes broadcasts bypass a VPN default network on devices where that is required.
     */
    fun setSocketBinder(binder: ((DatagramSocket) -> Unit)?) {
        socketBinder = binder
    }

    fun startBeacon(savedPeersProvider: () -> List<LanSavedPeer>) {
        if (session != null) return
        val ms = try {
            MulticastSocket(null).apply {
                reuseAddress = true
                // Bind the IPv4 wildcard explicitly: the default wildcard on Android is IPv6
                // dual-stack, and network-bound IPv4 broadcasts from that socket are not
                // reliable when a VPN owns the default network.
                bind(InetSocketAddress(InetAddress.getByName("0.0.0.0"), LanControlProtocol.BEACON_PORT))
                broadcast = true
            }
        } catch (e: Exception) {
            Log.w("AirTossLan", "beacon bind to UDP 47893 failed", e)
            return
        }
        try {
            socketBinder?.invoke(ms)
        } catch (_: Exception) {
        }
        try {
            ms.joinGroup(InetAddress.getByName(LanControlProtocol.MULTICAST_ADDRESS))
        } catch (_: Exception) {
        }
        // Dedicated IPv4 sender socket on an ephemeral port. On Android 17 a socket bound directly
        // to a Network can block forever in send() for subnet broadcasts; the receiver stays on
        // UDP 47893 (peers reply there), while all probes leave through this process-bound socket.
        val sender = try {
            DatagramSocket(InetSocketAddress(InetAddress.getByName("0.0.0.0"), 0)).apply { broadcast = true }
        } catch (e: Exception) {
            Log.w("AirTossLan", "dedicated sender socket failed; using beacon socket", e)
            ms
        }
        val newSession = BeaconSession(ms, sender)
        try {
            newSession.multicastLock = multicastLockProvider?.let { provider ->
                try { provider.acquire() } catch (_: Exception) { null }
            }
        } catch (_: Exception) {
        }
        session = newSession

        val receiver = Thread({
            val buf = ByteArray(2048)
            while (newSession.active.get()) {
                try {
                    val pkt = DatagramPacket(buf, buf.size)
                    ms.receive(pkt)
                    if (!newSession.active.get()) break
                    val text = String(pkt.data, pkt.offset, pkt.length, Charsets.UTF_8)
                    val obj = JSONObject(text)
                    val id = obj.optString("device_id", "")
                    if (id.isEmpty() || id.equals(localDeviceId(), ignoreCase = true)) continue
                    val type = obj.optString("type", "")
                    if (type.equals("discover", ignoreCase = true)) {
                        Log.i("AirTossLan", "discover from ${pkt.address.hostAddress}")
                        sendAnnounce(newSession, pkt.address)
                    } else if (type.equals("announce", ignoreCase = true)) {
                        val p = obj.optInt("port", 0)
                        val hostIp = pkt.address?.hostAddress.orEmpty()
                        if (p in 1..65535 && isAllowedLanHost(hostIp)) {
                            Log.i("AirTossLan", "announce from $hostIp:$p id=$id")
                            discovered[keyOf(id)] = DiscoveredLanPeer(
                                deviceId = id,
                                name = (obj.opt("device_name") as? String).orEmpty().ifBlank { hostIp },
                                platform = (obj.opt("platform") as? String).orEmpty().ifBlank { "unknown" },
                                host = hostIp,
                                port = p,
                                seenMs = clockMs()
                            )
                            publish(savedPeersProvider())
                        }
                    }
                } catch (_: Exception) {
                    if (!newSession.active.get()) break
                }
            }
        }, "airtoss-lan-beacon").apply {
            isDaemon = true
        }

        val discoverer = Thread({
            try {
                while (newSession.active.get()) {
                    broadcastDiscoverOnce(newSession)
                    try {
                        Thread.sleep(DISCOVER_INTERVAL_MS)
                    } catch (_: InterruptedException) {
                        break
                    }
                }
            } catch (e: Exception) {
                Log.w("AirTossLan", "discovery loop stopped unexpectedly", e)
            }
        }, "airtoss-lan-discover").apply {
            isDaemon = true
        }
        newSession.receiver = receiver
        newSession.discoverer = discoverer
        try {
            receiver.start()
            discoverer.start()
            Log.i("AirTossLan", "beacon started; targets=${discoverTargets()}")
        } catch (_: Exception) {
            stopBeacon()
        }
    }

    fun stopBeacon() {
        val current = session
        session = null
        if (current == null) return
        current.active.set(false)
        try { current.socket.close() } catch (_: Exception) {}
        if (current.senderSocket !== current.socket) {
            try { current.senderSocket.close() } catch (_: Exception) {}
        }
        try { current.discoverer?.interrupt() } catch (_: Exception) {}
        try { current.receiver?.interrupt() } catch (_: Exception) {}
        try { current.multicastLock?.close() } catch (_: Exception) {}
        // Closing the socket and interrupting the sleeper unblock both loops; join briefly so a
        // quick stop/start cycle does not leave the old threads competing for the beacon port.
        try { current.discoverer?.join(200) } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
        } catch (_: Exception) {
        }
        try { current.receiver?.join(200) } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
        } catch (_: Exception) {
        }
    }

    /** Sends one round of discovery probes immediately, even if the periodic loop is not running. */
    fun broadcastDiscover() {
        val current = session
        Thread({
            if (current != null) {
                broadcastDiscoverOnce(current)
            } else {
                sendDiscoverOnTemporarySocket()
            }
        }, "airtoss-lan-discover-manual").apply {
            isDaemon = true
            start()
        }
    }

    private fun broadcastDiscoverOnce(current: BeaconSession) {
        if (!current.active.get()) return
        val payload = discoverPayload()
        val targets = discoverTargets()
        Log.i("AirTossLan", "sending discover to $targets")
        try {
            current.senderSocket.broadcast = true
        } catch (_: Exception) {
        }
        for (target in targets) {
            if (!current.active.get()) break
            sendDatagram(current.senderSocket, current.sendLock, target, payload)
        }
        Log.i("AirTossLan", "discover round sent")
    }

    private fun sendDiscoverOnTemporarySocket() {
        var sock: DatagramSocket? = null
        try {
            sock = openTemporaryDiscoverSocket()
            val payload = discoverPayload()
            try {
                sock.broadcast = true
            } catch (_: Exception) {
            }
            val lock = Any()
            for (target in discoverTargets()) {
                sendDatagram(sock, lock, target, payload)
            }
        } catch (_: Exception) {
        } finally {
            try { sock?.close() } catch (_: Exception) {}
        }
    }

    private fun openTemporaryDiscoverSocket(): DatagramSocket {
        return DatagramSocket(InetSocketAddress(InetAddress.getByName("0.0.0.0"), 0)).apply { broadcast = true }
    }

    private fun discoverPayload(): ByteArray =
        JSONObject()
            .put("type", "discover")
            .put("device_id", localDeviceId())
            .toString()
            .toByteArray(Charsets.UTF_8)

    private fun discoverTargets(): List<String> {
        val targets = LinkedHashSet<String>()
        // Directed subnet broadcasts first: they are the probes that escape a VPN default route.
        targets.addAll(LanDiscoveryRules.directedBroadcastTargets(snapshotAddresses()))
        targets.add("255.255.255.255")
        targets.add(LanControlProtocol.MULTICAST_ADDRESS)
        return targets.toList()
    }

    /** One bad target or a transient send error must not abort the remaining probes. */
    private fun sendDatagram(sock: DatagramSocket, lock: Any, target: String, payload: ByteArray) {
        try {
            val address = InetAddress.getByName(target)
            val packet = DatagramPacket(payload, payload.size, address, LanControlProtocol.BEACON_PORT)
            synchronized(lock) {
                sock.send(packet)
            }
        } catch (e: Exception) {
            Log.w("AirTossLan", "discovery send to $target failed: ${e.message}")
        }
    }

    private fun sendAnnounce(current: BeaconSession, target: InetAddress) {
        val port = localServerPort()
        if (port <= 0 || !current.active.get()) return
        try {
            val payload = JSONObject()
                .put("type", "announce")
                .put("device_id", localDeviceId())
                .put("device_name", localDeviceName())
                .put("platform", "android")
                .put("port", port)
                .toString()
                .toByteArray(Charsets.UTF_8)
            val packet = DatagramPacket(payload, payload.size, target, LanControlProtocol.BEACON_PORT)
            synchronized(current.sendLock) {
                if (current.active.get()) current.senderSocket.send(packet)
            }
        } catch (_: Exception) {
        }
    }

    fun publish(savedPeers: List<LanSavedPeer>) {
        val now = clockMs()
        val map = linkedMapOf<String, LanPeerUi>()
        for (saved in savedPeers) {
            val key = keyOf(saved.deviceId)
            val live = discovered[key]?.takeIf {
                now - it.seenMs < DISCOVERED_TTL_MS && isAllowedLanHost(it.host)
            }
            val host = live?.host ?: saved.host
            val port = live?.port ?: saved.port
            val cached = remoteStates[key]
            if (cached != null && now - cached.verifiedAtMs <= stateTtlMs) {
                val st = cached.json
                val activeNow = st.optBoolean("active", false)
                map[key] = LanPeerUi(
                    deviceId = saved.deviceId,
                    name = jsonNullableString(st, "device_name") ?: saved.name,
                    platform = jsonNullableString(st, "platform") ?: saved.platform,
                    host = host,
                    port = port,
                    paired = true,
                    online = true,
                    active = activeNow,
                    status = jsonNullableString(st, "status") ?: if (activeNow) "正在播放" else "在线",
                    currentReceiverId = jsonNullableString(st, "current_receiver_id"),
                    currentReceiverName = jsonNullableString(st, "current_receiver_name"),
                    volume = if (!st.has("volume") || st.isNull("volume")) null else st.optInt("volume"),
                    latencyMs = st.optInt("latency_ms", 240),
                    canConnect = st.optBoolean("can_connect", saved.platform == "windows"),
                    liveLatency = st.optBoolean("live_latency", false),
                    canRequestConnect = st.optBoolean("can_request_connect", false),
                    streaming = st.optBoolean("streaming", activeNow),
                    packetsSent = jsonLong(st, "packets_sent", 0L),
                    handoffReleaseOnReady = st.optBoolean("handoff_release_on_ready", false),
                    lastStateAtMs = cached.verifiedAtMs
                )
            } else {
                val beaconOnly = live != null && key !in httpSucceededOnce
                val statusText = peerErrorStatus[key]
                    ?: if (beaconOnly) "在线（点击刷新）" else if (live != null) "状态已过期" else "离线或未响应"
                map[key] = LanPeerUi(
                    deviceId = saved.deviceId,
                    name = saved.name,
                    platform = saved.platform,
                    host = host,
                    port = port,
                    paired = true,
                    online = beaconOnly,
                    active = false,
                    status = statusText,
                    canConnect = saved.platform == "windows",
                    streaming = false,
                    lastStateAtMs = cached?.verifiedAtMs ?: 0L
                )
            }
        }
        for (b in discovered.values) {
            if (now - b.seenMs >= DISCOVERED_TTL_MS || !isAllowedLanHost(b.host)) continue
            val key = keyOf(b.deviceId)
            if (!map.containsKey(key)) {
                map[key] = LanPeerUi(
                    deviceId = b.deviceId,
                    name = b.name,
                    platform = b.platform,
                    host = b.host,
                    port = b.port,
                    paired = false,
                    online = true,
                    status = "未配对"
                )
            }
        }
        _peers.value = map.values.toList()
    }

    suspend fun pair(host: String, port: Int, pin: String): LanSavedPeer = withContext(Dispatchers.IO) {
        val targetHost = host.trim()
        if (!isAllowedLanHost(targetHost) || port !in 1..65535) {
            val reason = IllegalArgumentException("address outside private IPv4 or invalid port")
            throw IllegalStateException(LanPairDiagnostics.messageForException(reason, targetHost, port))
        }
        val body = JSONObject()
            .put("pin", pin.trim())
            .put("client_id", localDeviceId())
            .put("client_name", localDeviceName())
            .put("platform", "android")
        val (code, text) = try {
            httpRequest("POST", "http://$targetHost:$port/pair", null, body)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            throw IllegalStateException(LanPairDiagnostics.messageForException(e, targetHost, port))
        }
        if (code !in 200..299) {
            throw IllegalStateException(LanPairDiagnostics.messageForHttpStatus(code, targetHost, port))
        }
        val json = try { JSONObject(text) } catch (_: Exception) { JSONObject() }
        val token = json.optString("token", "").trim()
        if (token.isEmpty()) {
            throw IllegalStateException(LanPairDiagnostics.messageForMissingToken())
        }
        val deviceId = json.optString("device_id", "").trim()
        if (deviceId.isEmpty()) {
            throw IllegalStateException(LanPairDiagnostics.messageForIncompleteReply())
        }
        LanSavedPeer(
            deviceId = deviceId,
            name = json.optString("device_name", targetHost).ifBlank { targetHost },
            platform = json.optString("platform", "windows").ifBlank { "windows" },
            host = targetHost,
            port = port,
            token = token
        )
    }

    suspend fun refreshPeer(peer: LanSavedPeer, savedPeers: List<LanSavedPeer>): JSONObject? = withContext(Dispatchers.IO) {
        val key = keyOf(peer.deviceId)
        val target = resolve(peer)
        if (!isAllowedLanEndpoint(target)) {
            clearPeerState(key, savedPeers)
            return@withContext null
        }
        val response = fetchState(peer, target)
        val obj = response?.takeIf { it.first in 200..299 }?.let { parseObjectSafe(it.second) }
        if (obj == null) {
            clearPeerState(key, savedPeers)
            return@withContext null
        }
        if (!identityMatches(peer, obj)) {
            onIdentityMismatch(key, target, savedPeers)
            return@withContext null
        }
        onStateVerified(peer, key, target, obj, savedPeers)
        obj
    }

    private fun fetchState(peer: LanSavedPeer, target: Pair<String, Int>): Pair<Int, String>? {
        return try {
            httpRequest("GET", "http://${target.first}:${target.second}/v1/state", peer.token, null, 3_500, 4_500)
        } catch (e: CancellationException) {
            throw e
        } catch (_: Exception) {
            null
        }
    }

    private fun parseObjectSafe(text: String): JSONObject? =
        try { JSONObject(text) } catch (_: Exception) { null }

    private fun identityMatches(peer: LanSavedPeer, obj: JSONObject): Boolean {
        val id = (obj.opt("device_id") as? String).orEmpty()
        return id.isEmpty() || id.equals(peer.deviceId, ignoreCase = true)
    }

    private fun clearPeerState(key: String, savedPeers: List<LanSavedPeer>) {
        remoteStates.remove(key)
        publish(savedPeers)
    }
    private fun onIdentityMismatch(key: String, target: Pair<String, Int>, savedPeers: List<LanSavedPeer>) {
        remoteStates.remove(key)
        verifiedEndpoints.remove(key)
        val live = discovered[key]
        if (live != null && live.host == target.first && live.port == target.second) {
            discovered.remove(key, live)
        }
        peerErrorStatus[key] = "地址指向其他设备，正在重新发现"
        requestRediscover(key)
        publish(savedPeers)
    }

    private fun onStateVerified(
        peer: LanSavedPeer,
        key: String,
        target: Pair<String, Int>,
        obj: JSONObject,
        savedPeers: List<LanSavedPeer>
    ) {
        val now = clockMs()
        remoteStates[key] = CachedRemoteState(obj, now, target.first, target.second)
        httpSucceededOnce.add(key)
        peerErrorStatus.remove(key)
        verifiedEndpoints[key] = CachedEndpoint(target.first, target.second, now)
        notifyVerifiedEndpoint(peer, target, obj)
        publish(savedPeers)
    }

    private fun notifyVerifiedEndpoint(peer: LanSavedPeer, target: Pair<String, Int>, obj: JSONObject) {
        val callback = onVerifiedEndpoint ?: return
        val responseId = (obj.opt("device_id") as? String).orEmpty()
        if (responseId.isEmpty() || !responseId.equals(peer.deviceId, ignoreCase = true)) return
        if (target.first == peer.host && target.second == peer.port) return
        val endpoint = target.first to target.second
        val key = keyOf(peer.deviceId)
        if (lastNotifiedEndpoint[key] == endpoint) return
        lastNotifiedEndpoint[key] = endpoint
        try { callback.invoke(peer.deviceId, target.first, target.second) } catch (_: Exception) {}
    }

    private fun requestRediscover(key: String) {
        val now = clockMs()
        val last = lastRediscoverMs[key]
        if (last != null && now - last < REDISCOVER_THROTTLE_MS) return
        lastRediscoverMs[key] = now
        try { broadcastDiscover() } catch (_: Exception) {}
    }

    suspend fun post(
        peer: LanSavedPeer,
        path: String,
        body: JSONObject?,
        savedPeers: List<LanSavedPeer>
    ): JSONObject? = withContext(Dispatchers.IO) {
        val target = resolve(peer)
        if (!isAllowedLanEndpoint(target)) throw IllegalStateException("对端地址无效或不在局域网内")
        val (code, text) = httpRequest("POST", "http://${target.first}:${target.second}$path", peer.token, body, 4_000, 12_000)
        if (code !in 200..299) {
            val serverError = parseObjectSafe(text)?.let { jsonNullableString(it, "error") }
            throw IllegalStateException(serverError ?: "远端操作失败（HTTP $code）")
        }
        refreshPeer(peer, savedPeers)
    }

    suspend fun refreshAll(savedPeers: List<LanSavedPeer>) {
        for (peer in savedPeers) refreshPeer(peer, savedPeers)
    }

    private fun resolve(peer: LanSavedPeer): Pair<String, Int> {
        val key = keyOf(peer.deviceId)
        val now = clockMs()
        val live = discovered[key]
        if (live != null && now - live.seenMs < DISCOVERED_TTL_MS && isAllowedLanEndpoint(live.host to live.port)) {
            return live.host to live.port
        }
        val verified = verifiedEndpoints[key]
        if (verified != null && now - verified.verifiedAtMs < VERIFIED_ENDPOINT_TTL_MS && isAllowedLanEndpoint(verified.host to verified.port)) {
            return verified.host to verified.port
        }
        return peer.host to peer.port
    }

    private fun isAllowedLanEndpoint(endpoint: Pair<String, Int>): Boolean =
        endpoint.second in 1..65535 && isAllowedLanHost(endpoint.first)

    private fun isAllowedLanHost(host: String): Boolean {
        if (!LanControlProtocol.isPrivateV4(host)) return false
        return allowLoopback || !host.startsWith("127.")
    }

    private fun httpRequest(
        method: String,
        urlStr: String,
        token: String?,
        body: JSONObject?,
        connectTimeoutMs: Int = 3_500,
        readTimeoutMs: Int = 4_500
    ): Pair<Int, String> {
        val url = URL(urlStr)
        require(isAllowedLanHost(url.host)) { "请输入可信局域网内的 IPv4 地址" }
        val conn = (url.openConnection(java.net.Proxy.NO_PROXY) as HttpURLConnection).apply {
            requestMethod = method
            connectTimeout = connectTimeoutMs
            readTimeout = readTimeoutMs
            useCaches = false
            instanceFollowRedirects = false
            if (!token.isNullOrBlank()) {
                setRequestProperty("Authorization", "Bearer $token")
            }
            if (body != null) {
                doOutput = true
                setRequestProperty("Content-Type", "application/json; charset=utf-8")
                outputStream.use { it.write(body.toString().toByteArray(Charsets.UTF_8)) }
            }
        }
        return try {
            val code = conn.responseCode
            val stream = if (code in 200..299) conn.inputStream else conn.errorStream
            val text = stream?.bufferedReader(Charsets.UTF_8)?.use { it.readText() }.orEmpty()
            code to text
        } finally {
            conn.disconnect()
        }
    }

    private fun keyOf(deviceId: String): String = deviceId.lowercase(java.util.Locale.ROOT)

    private fun jsonNullableString(obj: JSONObject, key: String): String? =
        (obj.opt(key) as? String)?.trim()?.ifBlank { null }

    private fun jsonLong(obj: JSONObject, key: String, fallback: Long): Long {
        return when (val v = obj.opt(key)) {
            is Int -> v.toLong()
            is Long -> v
            else -> fallback
        }
    }

    companion object {
        const val STATE_TTL_MS: Long = 15_000L
        private const val DISCOVER_INTERVAL_MS = 4_000L
        private const val DISCOVERED_TTL_MS = 120_000L
        private const val VERIFIED_ENDPOINT_TTL_MS = 120_000L
        private const val REDISCOVER_THROTTLE_MS = 30_000L

        /** All usable LAN IPv4 addresses (RFC 1918 + 169.254 link-local), excluding VPN/cellular interfaces. */
        fun localIpv4Addresses(): List<String> = try {
            LanDiscoveryRules.localIpv4(snapshotAddresses())
        } catch (_: Exception) {
            emptyList()
        }

        private fun snapshotAddresses(): List<LanAddressEntry> {
            val result = mutableListOf<LanAddressEntry>()
            try {
                val interfaces = NetworkInterface.getNetworkInterfaces() ?: return result
                for (iface in interfaces.toList()) {
                    try {
                        if (!iface.isUp || iface.isLoopback) continue
                        val name = iface.name ?: ""
                        if (!LanDiscoveryRules.isUsableInterfaceName(name)) continue
                        for (ia in iface.interfaceAddresses) {
                            val address = ia.address as? Inet4Address ?: continue
                            val host = address.hostAddress ?: continue
                            result.add(
                                LanAddressEntry(
                                    interfaceName = name,
                                    address = host,
                                    prefixLength = ia.networkPrefixLength.toInt(),
                                    broadcast = ia.broadcast?.hostAddress
                                )
                            )
                        }
                    } catch (_: Exception) {
                    }
                }
            } catch (_: Exception) {
            }
            return result
        }
    }
}
