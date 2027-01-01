package com.airtoss.android

import android.app.Application
import android.content.Context
import android.media.AudioManager
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.os.Build
import android.os.SystemClock
import android.util.Log
import com.airtoss.android.discovery.HomePodDiscovery
import com.airtoss.android.lan.LanControlDelegate
import com.airtoss.android.lan.LanControlProtocol
import com.airtoss.android.lan.LanControlServer
import com.airtoss.android.lan.LanPeerClient
import com.airtoss.android.model.CaptureMode
import com.airtoss.android.model.DeviceIdentity
import com.airtoss.android.model.EqPreset
import com.airtoss.android.model.HomePodDevice
import com.airtoss.android.model.LanPairedClient
import com.airtoss.android.model.LanSavedPeer
import com.airtoss.android.model.StreamUiState
import com.airtoss.android.security.CredentialStore
import com.airtoss.android.service.AirTossStreamService
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject
import java.util.UUID
import java.util.concurrent.atomic.AtomicReference

data class RemoteConnectRequest(
    val target: HomePodDevice,
    val force: Boolean,
    val createdAt: Long = android.os.SystemClock.elapsedRealtime()
)

data class HandoffRequest(
    val source: LanSavedPeer,
    val sourceReceiverId: String,
    val target: HomePodDevice,
    val requiresInboundAuthorization: Boolean = true,
    val createdAt: Long = android.os.SystemClock.elapsedRealtime()
)

class AirTossApp : Application(), LanControlDelegate {
    companion object {
        /** A handoff request older than this is never allowed to release the original sender. */
        const val HANDOFF_FRESHNESS_MS = 120_000L
    }

    private val _handoff = MutableStateFlow<HandoffRequest?>(null)
    /** Incoming handoff request awaiting user confirmation (drives the dialog). */
    val handoff: StateFlow<HandoffRequest?> = _handoff

    /**
     * Armed handoff that is waiting for the phone capture to actually start. Kept separate from
     * [handoff] so dismissing the dialog can never notify the original sender to release playback.
     */
    private val pendingHandoff = AtomicReference<HandoffRequest?>(null)

    fun dismissHandoff() {
        _handoff.value = null
        clearHandoff()
    }

    /**
     * Arms a handoff for the capture start that is about to happen. Suspend-free and thread-safe.
     * The service consumes it only after phone capture really started and only then tells the
     * original sender to release playback. Never POST /v1/handoff-release before that point.
     */
    fun armHandoff(request: HandoffRequest) {
        pendingHandoff.set(request)
        log("已登记接力：${request.source.name} → ${request.target.name}（手机采集启动成功后才释放原设备）")
    }

    /** Drops any armed handoff without notifying the original sender (cancel/deny/failure/stop). */
    fun clearHandoff() {
        pendingHandoff.set(null)
    }

    fun peekPendingHandoff(): HandoffRequest? = pendingHandoff.get()

    /**
     * One-shot consume used by AirTossStreamService once the phone capture (and the native session)
     * has started. Returns the armed request only when it targets [targetDeviceId], is fresh
     * (<120s) and still authorized. Any armed request is cleared so a stale or failed handoff can
     * never release the source later.
     */
    internal fun consumeHandoffFor(targetDeviceId: String): HandoffRequest? {
        val request = pendingHandoff.getAndSet(null) ?: return null
        if (request.target.id != targetDeviceId) {
            log("接力目标已变化（${request.target.name}），已丢弃待释放请求，不会通知原设备释放")
            return null
        }
        val ageMs = SystemClock.elapsedRealtime() - request.createdAt
        if (ageMs < 0 || ageMs >= HANDOFF_FRESHNESS_MS) {
            log("接力请求已过期（${ageMs / 1000} 秒），不再通知原设备释放")
            return null
        }
        if (!_lanEnabled.value) {
            log("局域网多端互联未开启，无法通知原设备释放")
            return null
        }
        val hasReleaseToken = request.source.token.isNotBlank() && request.source.host.isNotBlank()
        val inboundAuthorized = pairedClients().any { it.clientId.equals(request.source.deviceId, true) }
        if (!hasReleaseToken && !inboundAuthorized) {
            log("原设备与本机的配对信息已失效，无法通知原设备释放")
            return null
        }
        if (request.requiresInboundAuthorization &&
            pairedClients().none { it.clientId.equals(request.source.deviceId, true) }
        ) {
            log("原设备未获本机授权，忽略接力释放")
            return null
        }
        return request
    }

    lateinit var credentialStore: CredentialStore
        private set
    lateinit var discovery: HomePodDiscovery
        private set
    lateinit var lanServer: LanControlServer
        private set
    lateinit var lanPeers: LanPeerClient
        private set
    lateinit var homePodPairing: HomePodPairingController
        private set

    private val _remoteConnectRequest = MutableStateFlow<RemoteConnectRequest?>(null)
    val remoteConnectRequest: StateFlow<RemoteConnectRequest?> = _remoteConnectRequest

    private val _pairedClientsFlow = MutableStateFlow<List<LanPairedClient>>(emptyList())
    val pairedClientsFlow: StateFlow<List<LanPairedClient>> = _pairedClientsFlow

    private val _allowRemoteConnect = MutableStateFlow(true)
    val allowRemoteConnect: StateFlow<Boolean> = _allowRemoteConnect
    private val _allowRemoteAudio = MutableStateFlow(true)
    val allowRemoteAudio: StateFlow<Boolean> = _allowRemoteAudio
    private val _themeMode = MutableStateFlow("system")
    val themeMode: StateFlow<String> = _themeMode
    private val _accentHex = MutableStateFlow("#265779")
    val accentHex: StateFlow<String> = _accentHex

    private val appScope = kotlinx.coroutines.CoroutineScope(kotlinx.coroutines.SupervisorJob() + kotlinx.coroutines.Dispatchers.IO)
    private val networkCallbackHandler = android.os.Handler(android.os.Looper.getMainLooper())
    private var lanNetworkCallback: ConnectivityManager.NetworkCallback? = null
    private val rebindRunnable = Runnable { bindLanProcessToWifi() }

    private val _streamState = MutableStateFlow(StreamUiState())
    val streamState: StateFlow<StreamUiState> = _streamState

    private val _localSpeakerOutput = MutableStateFlow(false)
    val localSpeakerOutput: StateFlow<Boolean> = _localSpeakerOutput
    private var speakerSnapshotVol: Int = -1
    private var speakerSnapshotMute: Boolean = false
    private var speakerSnapshotValid: Boolean = false

    private val _manualDevices = MutableStateFlow<List<HomePodDevice>>(emptyList())
    val manualDevices: StateFlow<List<HomePodDevice>> = _manualDevices

    private val _lanEnabled = MutableStateFlow(false)
    val lanEnabled: StateFlow<Boolean> = _lanEnabled

    private val _lanPin = MutableStateFlow("")
    val lanPin: StateFlow<String> = _lanPin

    private val _lanClientCount = MutableStateFlow(0)
    val lanClientCount: StateFlow<Int> = _lanClientCount

    private val timeFmt = java.time.format.DateTimeFormatter.ofPattern("HH:mm:ss")

    @Volatile var mainActivityVisible = false

    override fun onCreate() {
        super.onCreate()
        credentialStore = CredentialStore(this)
        _localSpeakerOutput.value = false
        credentialStore.putBoolean("local_speaker_output", false)
        discovery = HomePodDiscovery(this)
        _lanEnabled.value = credentialStore.getBoolean("lan_enabled", false)
        _lanPin.value = credentialStore.getOrCreateEncryptedString("lan_pin") { LanControlProtocol.generatePin() }
        _lanClientCount.value = credentialStore.loadLanClients().size
        _pairedClientsFlow.value = credentialStore.loadLanClients()
        _allowRemoteConnect.value = credentialStore.getBoolean("lan_allow_remote_connect", true)
        _allowRemoteAudio.value = credentialStore.getBoolean("lan_allow_remote_audio", true)
        _themeMode.value = credentialStore.getString("theme_mode", "system")
        _accentHex.value = credentialStore.getString("accent_hex", "#265779")
        loadManualDevices()
        homePodPairing = HomePodPairingController(credentialStore) { msg -> log(msg) }

        val savedLatency = credentialStore.getInt("latency_ms", 240).coerceIn(0, 2000)
        val savedCapture = credentialStore.getString("capture_mode")
            .let { name -> CaptureMode.entries.firstOrNull { it.name == name } }
        val savedEq = credentialStore.getString("eq_gains")
            .split(',').map { it.toFloatOrNull() ?: 0f }.toFloatArray()
        updateState {
            it.copy(latencyMs = savedLatency, captureMode = savedCapture ?: it.captureMode, eqGains = EqPreset.clamp(savedEq))
        }

        lanServer = LanControlServer(this)
        lanPeers = LanPeerClient(
            localDeviceId = { deviceId },
            localDeviceName = { deviceName },
            localServerPort = { lanServer.port },
            onVerifiedEndpoint = { did, host, port ->
                val updated = savedLanPeers().filter { it.deviceId.equals(did, true) }.map { it.copy(host = host, port = port) }
                if (updated.isNotEmpty()) {
                    synchronized(credentialStore) {
                        updated.forEach { credentialStore.upsertLanPeer(it) }
                    }
                    lanPeers.publish(savedLanPeers())
                }
            }
        )
        // Discovery must leave through Wi-Fi even when a VPN TUN (for example FlClash) owns the
        // default network. Binding the beacon socket to the Wi-Fi Network keeps directed subnet
        // broadcasts on the home LAN instead of routing them into the tunnel.
        lanPeers.setSocketBinder { socket -> bindBeaconSocketToWifi(socket) }
        lanPeers.setMulticastLockProvider {
            val wm = getSystemService(Context.WIFI_SERVICE) as? android.net.wifi.WifiManager
                ?: error("wifi service unavailable")
            val lock = wm.createMulticastLock("airtoss-lan").apply {
                setReferenceCounted(false)
                acquire()
            }
            AutoCloseable { runCatching { if (lock.isHeld) lock.release() } }
        }
        bindLanProcessToWifi()
        registerLanNetworkCallback()
        if (_lanEnabled.value) {
            startLanServices()
        }
        startBackgroundLanRefresh()
        discovery.start()
        log("AirToss ${BuildConfig.VERSION_NAME} 已启动")
    }

    fun startLanServices() {
        if (!lanServer.start(LanControlProtocol.CONTROL_PORT)) {
            _lanEnabled.value = false
            credentialStore.putBoolean("lan_enabled", false)
            updateState { it.copy(lastError = "中枢端口 47892 已被占用，请先关闭另一版 AirToss") }
            return
        }
        lanPeers.startBeacon { credentialStore.loadLanPeers() }
        lanPeers.publish(credentialStore.loadLanPeers())
    }

    /** Binds the discovery socket to the active non-VPN Wi-Fi/Ethernet network when one exists. */
    private fun bindBeaconSocketToWifi(socket: java.net.DatagramSocket) {
        try {
            val cm = getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager ?: return
            val candidates = cm.allNetworks
            val lanNetwork = candidates.firstOrNull { network ->
                val caps = cm.getNetworkCapabilities(network) ?: return@firstOrNull false
                if (caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) return@firstOrNull false
                caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
                    caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)
            } ?: return
            lanNetwork.bindSocket(socket)
            Log.i("AirTossLan", "discovery socket bound to LAN network $lanNetwork")
        } catch (_: Exception) {
        }
    }

    /**
     * AirToss only talks to the home LAN (HomePod, Windows hub). When a VPN TUN owns the default
     * network, broadcasts and mDNS can be swallowed by the tunnel. Binding the process default
     * network to the non-VPN Wi-Fi/Ethernet network keeps discovery and hub traffic on the LAN.
     */
    private var lastBoundLanNetwork: android.net.Network? = null
    private var networkBoundOnce: Boolean = false

        private fun bindLanProcessToWifi() {
        try {
            val cm = getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager ?: return
            val lanNetwork = cm.allNetworks.filter { network ->
                val caps = cm.getNetworkCapabilities(network) ?: return@filter false
                !caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN) &&
                    (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
                        caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET))
            }.maxByOrNull { network ->
                val caps = cm.getNetworkCapabilities(network)
                if (caps?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true) 2 else 1
            }
            if (networkBoundOnce && lanNetwork == lastBoundLanNetwork) return
            lastBoundLanNetwork = lanNetwork
            networkBoundOnce = true
            val ok = cm.bindProcessToNetwork(lanNetwork)
            Log.i("AirTossLan", "bindProcessToNetwork changed -> $ok network=$lanNetwork")
        } catch (t: Throwable) {
            Log.w("AirTossLan", "bindProcessToNetwork failed", t)
        }
    }

    private fun registerLanNetworkCallback() {
        if (lanNetworkCallback != null) return
        try {
            val cm = getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager ?: return
            val req = android.net.NetworkRequest.Builder()
                .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
                .addTransportType(NetworkCapabilities.TRANSPORT_ETHERNET)
                .build()
            val cb = object : ConnectivityManager.NetworkCallback() {
                override fun onAvailable(network: android.net.Network) = scheduleRebind()
                override fun onLost(network: android.net.Network) = scheduleRebind()
                override fun onCapabilitiesChanged(network: android.net.Network, caps: NetworkCapabilities) = scheduleRebind()
                private fun scheduleRebind() {
                    networkCallbackHandler.removeCallbacks(rebindRunnable)
                    networkCallbackHandler.postDelayed(rebindRunnable, 1000)
                }
            }
            lanNetworkCallback = cb
            cm.registerNetworkCallback(req, cb)
        } catch (t: Throwable) {
            Log.w("AirTossLan", "network callback registration failed", t)
        }
    }

    private fun startBackgroundLanRefresh() {
        appScope.launch {
            while (true) {
                kotlinx.coroutines.delay(8_000L)
                if (_lanEnabled.value) {
                    val peers = savedLanPeers()
                    if (peers.isNotEmpty()) runCatching { lanPeers.refreshAll(peers) }
                }
            }
        }
    }

    fun setLanEnabled(enabled: Boolean) {
        _lanEnabled.value = enabled
        credentialStore.putBoolean("lan_enabled", enabled)
        if (enabled) {
            bindLanProcessToWifi()
            startLanServices()
        } else {
            dismissHandoff()
            lanPeers.stopBeacon()
            lanServer.stop()
        }
    }

    fun refreshLanPin() {
        val next = LanControlProtocol.generatePin()
        _lanPin.value = next
        credentialStore.putEncryptedString("lan_pin", next)
    }

    fun clearLanClients() {
        dismissHandoff()
        synchronized(credentialStore) {
            credentialStore.saveLanClients(emptyList())
        }
        _lanClientCount.value = 0
        _pairedClientsFlow.value = emptyList()
        log("已清空所有局域网授权控端")
    }

    fun setAllowRemoteConnectControl(enabled: Boolean) {
        _allowRemoteConnect.value = enabled
        credentialStore.putBoolean("lan_allow_remote_connect", enabled)
    }

    fun setAllowRemoteAudioControl(enabled: Boolean) {
        _allowRemoteAudio.value = enabled
        credentialStore.putBoolean("lan_allow_remote_audio", enabled)
    }

    fun setThemeMode(mode: String) {
        if (mode !in listOf("system", "light", "dark")) return
        _themeMode.value = mode
        credentialStore.putString("theme_mode", mode)
    }

    fun setAccentHex(hex: String) {
        if (!hex.matches(Regex("^#[0-9A-Fa-f]{6}$"))) return
        _accentHex.value = hex.uppercase()
        credentialStore.putString("accent_hex", _accentHex.value)
    }

    fun markStutter() {
        log("用户标记了一次卡顿位置")
    }

    fun revokeLanClient(clientId: String) {
        synchronized(credentialStore) {
            val next = credentialStore.loadLanClients().filterNot { it.clientId.equals(clientId, true) }
            credentialStore.saveLanClients(next)
            _pairedClientsFlow.value = next
            _lanClientCount.value = next.size
        }
        log("已撤销单个控端的本机授权")
    }

    override fun authorize(caller: LanPairedClient, action: String): String? {
        val blocked = credentialStore.getString("lan_blocked_clients", "")
            .split(',').any { DeviceIdentity.normalize(it) == DeviceIdentity.normalize(caller.clientId) }
        if (blocked) return "该控端已被本机禁用"
        if (action == "connect" || action == "disconnect" || action == "handoff_release") {
            if (!_allowRemoteConnect.value) return "本机设置已禁止远程连接与断开控制"
        }
        if (action == "volume" || action == "mute" || action == "latency") {
            if (!_allowRemoteAudio.value) return "本机设置已禁止远程音量与延迟调整"
        }
        return null
    }

    fun saveLanPeer(peer: LanSavedPeer) {
        val next = credentialStore.loadLanPeers().filterNot { it.deviceId.equals(peer.deviceId, true) } + peer
        credentialStore.saveLanPeers(next)
        lanPeers.publish(next)
    }

    fun removeLanPeer(deviceId: String) {
        synchronized(credentialStore) {
            val next = credentialStore.loadLanPeers().filterNot { it.deviceId.equals(deviceId, true) }
            credentialStore.saveLanPeers(next)
        }
        lanPeers.publish(savedLanPeers())
    }

    fun removeManualDevice(id: String) {
        val next = _manualDevices.value.filterNot { it.id == id }
        _manualDevices.value = next
        saveManualDevices(next)
    }

    fun savedLanPeers(): List<LanSavedPeer> = credentialStore.loadLanPeers()

    fun updateState(transform: (StreamUiState) -> StreamUiState) {
        _streamState.update(transform)
    }

    fun log(message: String) {
        val line = "${java.time.LocalTime.now().format(timeFmt)}  $message"
        updateState { it.copy(logs = (listOf(line) + it.logs).take(120)) }
    }

    fun setLatencyMs(ms: Int) {
        val clamped = ms.coerceIn(0, 2000)
        credentialStore.putInt("latency_ms", clamped)
        updateState { it.copy(latencyMs = clamped) }
    }

    fun setCaptureMode(mode: CaptureMode) {
        credentialStore.putString("capture_mode", mode.name)
        updateState { it.copy(captureMode = mode) }
    }

    fun setLocalSpeakerOutput(enabled: Boolean) {
        if (_localSpeakerOutput.value == enabled) return
        _localSpeakerOutput.value = enabled
        credentialStore.putBoolean("local_speaker_output", enabled)
        appScope.launch {
            if (enabled) {
                val am = getSystemService(AudioManager::class.java)
                if (am != null) {
                    runCatching {
                        speakerSnapshotVol = am.getStreamVolume(AudioManager.STREAM_MUSIC)
                        speakerSnapshotMute = am.isStreamMute(AudioManager.STREAM_MUSIC)
                        speakerSnapshotValid = true
                    }
                }
                if (streamState.value.active || streamState.value.connecting) {
                    AirTossStreamService.stop(this@AirTossApp)
                    val deadline = SystemClock.elapsedRealtime() + 9_000L
                    while ((streamState.value.active || streamState.value.connecting) &&
                        SystemClock.elapsedRealtime() < deadline
                    ) {
                        kotlinx.coroutines.delay(150L)
                    }
                    kotlinx.coroutines.delay(1_500L)
                }
                applyLocalSpeakerAudible()
                log("已切换至本机扬声器播放")
            } else {
                val am = getSystemService(AudioManager::class.java)
                if (am != null && speakerSnapshotValid && speakerSnapshotVol >= 0) {
                    runCatching {
                        val maxVol = am.getStreamMaxVolume(AudioManager.STREAM_MUSIC)
                        am.setStreamVolume(
                            AudioManager.STREAM_MUSIC,
                            speakerSnapshotVol.coerceIn(0, maxVol),
                            0
                        )
                        am.setStreamMute(AudioManager.STREAM_MUSIC, speakerSnapshotMute)
                    }
                }
                log("已关闭本机扬声器切换")
            }
        }
    }

    fun clearLocalSpeakerSwitchOnly() {
        _localSpeakerOutput.value = false
        credentialStore.putBoolean("local_speaker_output", false)
    }

    private fun applyLocalSpeakerAudible() {
        val am = getSystemService(AudioManager::class.java) ?: return
        runCatching { am.setStreamMute(AudioManager.STREAM_MUSIC, false) }
        runCatching {
            val cur = am.getStreamVolume(AudioManager.STREAM_MUSIC)
            val maxVol = am.getStreamMaxVolume(AudioManager.STREAM_MUSIC)
            am.setStreamVolume(AudioManager.STREAM_MUSIC, maxOf(cur, 12).coerceAtMost(maxVol), 0)
        }
        runCatching { am.setStreamMute(AudioManager.STREAM_MUSIC, false) }
        val stillMuted = runCatching { am.isStreamMute(AudioManager.STREAM_MUSIC) }.getOrDefault(false)
        if (stillMuted) {
            runCatching {
                am.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_UNMUTE, 0)
            }
        }
    }

    fun showMediaVolume() {
        getSystemService(AudioManager::class.java)
            ?.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_SAME, AudioManager.FLAG_SHOW_UI)
    }

    fun setVolumePercent(percent: Int): Boolean {
        val clamped = percent.coerceIn(0, 100)
        updateState { it.copy(volume = clamped) }
        if (clamped > 0) credentialStore.putInt("last_nonzero_volume", clamped)
        return AirTossStreamService.setVolume(clamped)
    }

    fun toggleLocalMute(): Boolean {
        val cur = streamState.value.volume
        val target = if (cur > 0) 0 else credentialStore.getInt("last_nonzero_volume", 50).coerceIn(1, 100)
        return setVolumePercent(target)
    }

    fun previewEqGains(gains11: FloatArray) {
        val safe = EqPreset.clamp(gains11)
        updateState { it.copy(eqGains = safe) }
        AirTossStreamService.setEq(safe)
    }

    fun setEqGains(gains11: FloatArray) {
        val safe = EqPreset.clamp(gains11)
        credentialStore.putString("eq_gains", safe.joinToString(","))
        updateState { it.copy(eqGains = safe) }
        AirTossStreamService.setEq(safe)
    }

    fun allDevices(): List<HomePodDevice> =
        (discovery.devices.value + _manualDevices.value).distinctBy { it.id }

    fun addManualDevice(name: String, host: String, port: Int) {
        val d = HomePodDevice(
            id = "manual:$host:$port",
            name = name.ifBlank { host },
            host = host,
            port = port,
            isManual = true
        )
        val next = (_manualDevices.value.filterNot { it.id == d.id } + d)
        _manualDevices.value = next
        saveManualDevices(next)
    }

    private fun loadManualDevices() {
        val raw = credentialStore.getString("manual_devices", "[]")
        _manualDevices.value = try {
            val arr = JSONArray(raw)
            (0 until arr.length()).map { i ->
                val o = arr.getJSONObject(i)
                val h = o.getString("host")
                val p = o.optInt("port", 7000)
                HomePodDevice(
                    id = "manual:$h:$p",
                    name = o.optString("name", h),
                    host = h,
                    port = p,
                    isManual = true
                )
            }
        } catch (_: Exception) {
            emptyList()
        }
    }

    private fun saveManualDevices(list: List<HomePodDevice>) {
        val arr = JSONArray()
        list.forEach {
            arr.put(JSONObject().put("name", it.name).put("host", it.host).put("port", it.port))
        }
        credentialStore.putString("manual_devices", arr.toString())
    }

    // ---- LanControlDelegate (allows Windows AirToss to inspect/control Pixel) ----
    override val deviceId: String
        get() = credentialStore.getOrCreateString("lan_device_id") { UUID.randomUUID().toString().replace("-", "") }

    override val deviceName: String
        get() = "${Build.MANUFACTURER} ${Build.MODEL}".trim().ifBlank { "Android Pixel" }

    override val expectedPin: String
        get() = _lanPin.value

    override fun pairedClients(): List<LanPairedClient> = credentialStore.loadLanClients()

    override fun addPairedClient(client: LanPairedClient) {
        val next = synchronized(credentialStore) {
            credentialStore.upsertLanClient(client)
            credentialStore.loadLanClients()
        }
        _lanClientCount.value = next.size
        _pairedClientsFlow.value = next
        log("已授权局域网控端：${client.name}（${client.platform}）")
    }

    override fun stateJson(): JSONObject {
        val st = _streamState.value
        val devs = JSONArray()
        allDevices().forEach {
            devs.put(
                JSONObject()
                    .put("id", it.id)
                    .put("name", it.name)
                    .put("busy", it.busy && it.id != st.currentDeviceId)
                    .put("is_stereo", it.isStereo)
            )
        }
        val streaming = st.active && st.nativeStreaming
        return JSONObject()
            .put("device_id", deviceId)
            .put("device_name", deviceName)
            .put("platform", "android")
            .put("active", streaming)
            .put("streaming", streaming)
            .put("session_active", st.active || st.connecting)
            .put("status", st.status)
            .put("current_receiver_id", st.currentDeviceId ?: JSONObject.NULL)
            .put("current_receiver_name", st.currentDeviceName ?: JSONObject.NULL)
            .put("volume", if (streaming) st.volume else JSONObject.NULL)
            .put("volume_confirmed", st.active && st.volumeConfirmed)
            .put("packets_sent", st.sentPackets)
            .put("latency_ms", st.latencyMs)
            .put("target_latency_ms", st.latencyMs)
            .put("applied_latency_ms", st.appliedLatencyMs ?: st.latencyMs)
            .put("can_connect", canConnectRemotely())
            .put("can_request_connect", true)
            .put("handoff_release_on_ready", true)
            .put("live_latency", false)
            .put("devices", devs)
    }

    private fun canConnectRemotely(): Boolean {
        val state = streamState.value
        return BuildConfig.HAS_SHIZUKU && state.shizukuGranted &&
            state.captureMode == CaptureMode.SHIZUKU_SUBMIX && (mainActivityVisible || state.active)
    }

    override fun connect(receiverId: String?, force: Boolean, clientId: String, sourceReceiverId: String?): String? {
        val list = allDevices()
        val target = (if (receiverId.isNullOrBlank()) list.singleOrNull() else list.firstOrNull {
            it.id == receiverId || DeviceIdentity.matches(it.id, receiverId) || DeviceIdentity.matches(it.deviceId, receiverId)
        }) ?: return "手机端尚未发现指定 HomePod"
        val direct = canConnectRemotely()
        val handoff = if (sourceReceiverId.isNullOrBlank()) {
            null
        } else {
            val saved = savedLanPeers().firstOrNull { DeviceIdentity.normalize(it.deviceId) == DeviceIdentity.normalize(clientId) }
            val source = saved ?: LanSavedPeer(
                deviceId = clientId,
                name = pairedClients().firstOrNull { it.clientId.equals(clientId, true) }?.name ?: "AirToss 设备",
                platform = "unknown",
                host = "",
                port = 0,
                token = ""
            )
            HandoffRequest(source, sourceReceiverId, target)
        }
        _remoteConnectRequest.value = null
        if (!direct) {
            if (handoff == null) {
                _remoteConnectRequest.value = RemoteConnectRequest(target, force)
            } else {
                clearHandoff()
                _handoff.value = handoff
            }
            return null
        }
        clearHandoff()
        if (handoff == null && streamState.value.active && streamState.value.currentDeviceId == target.id) return null
        if (handoff != null) armHandoff(handoff)
        val intent = android.content.Intent(this, AirTossStreamService::class.java)
            .setAction(AirTossStreamService.ACTION_START_SHIZUKU)
            .putExtra(AirTossStreamService.EXTRA_DEVICE_ID, target.id)
            .putExtra(AirTossStreamService.EXTRA_FORCE, force)
        return try {
            startForegroundService(intent)
            null
        } catch (t: IllegalStateException) {
            clearHandoff()
            _remoteConnectRequest.value = RemoteConnectRequest(target, force)
            "Android 限制后台启动采集，已在手机弹出请求确认"
        }
    }

    fun dismissRemoteConnect() {
        _remoteConnectRequest.value = null
    }

    override fun disconnect(): String? {
        val ok = AirTossStreamService.requestStopAndAwait(this, 12_000L)
        if (!ok || streamState.value.active) return "停止音频会话超时，请检查手机端状态"
        return null
    }

    override fun releaseForHandoff(receiverId: String?): String? {
        val st = _streamState.value
        if (!st.active && !st.connecting) return null
        if (!receiverId.isNullOrBlank() && st.currentDeviceId != null && !DeviceIdentity.matches(st.currentDeviceId, receiverId) && st.currentDeviceId != receiverId) {
            return "原设备现已连接另一台音箱，请重新发起接力"
        }
        val ok = AirTossStreamService.requestStopAndAwait(this, 12_000L)
        if (!ok || streamState.value.active) return "释放播放超时，请检查手机端状态"
        return null
    }

    override fun setVolume(volume: Int): String? {
        if (!streamState.value.active) return "手机当前未在播放，无法远程调整音箱音量"
        val sent = setVolumePercent(volume)
        return if (sent) null else "音量命令未送达音频会话，请稍后重试"
    }

    override fun toggleMute(): String? {
        if (!streamState.value.active) return "手机当前未在播放，无法远程静音音箱"
        val sent = toggleLocalMute()
        return if (sent) null else "静音命令未送达音频会话"
    }

    override fun setLatency(latencyMs: Int): String? {
        setLatencyMs(latencyMs)
        return null
    }
}
