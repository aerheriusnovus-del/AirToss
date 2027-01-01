package com.airtoss.android.service

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.media.AudioManager
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.PowerManager
import android.os.SystemClock
import android.util.Log
import android.view.WindowManager
import androidx.core.app.NotificationCompat
import com.airtoss.android.AirTossApp
import com.airtoss.android.HandoffRequest
import com.airtoss.android.MainActivity
import com.airtoss.android.R
import com.airtoss.android.audio.AudioCaptureManager
import com.airtoss.android.engine.EngineCallback
import com.airtoss.android.engine.NativeEngine
import com.airtoss.android.model.CaptureMode
import com.airtoss.android.model.HomePodDevice
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancelChildren
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

class AirTossStreamService : Service() {
    companion object {
        private const val TAG = "AirTossStream"
        const val CHANNEL_ID = "airtoss_stream"
        const val NOTIFICATION_ID = 1001
        const val ACTION_START_SHIZUKU = "com.airtoss.android.START_SHIZUKU"
        const val ACTION_START_PROJECTION = "com.airtoss.android.START_PROJECTION"
        const val ACTION_STOP = "com.airtoss.android.STOP"
        const val EXTRA_RESULT_CODE = "result_code"
        const val EXTRA_RESULT_DATA = "result_data"
        const val EXTRA_DEVICE_ID = "device_id"
        const val EXTRA_FORCE = "force"

        private const val PIPELINE_THREAD_NAME = "airtoss-pipeline"
        private const val MAX_RETRIES = 2
        private const val HANDOFF_SIGNAL_TIMEOUT_MS = 25_000L
        private const val SIGNAL_THRESHOLD = 32

        private var activeHandle: Long = 0L
        private val handleLock = Any()
        private val pipeline = Executors.newSingleThreadExecutor { r ->
            Thread(r, PIPELINE_THREAD_NAME).apply { isDaemon = true }
        }
        private val volumeSeq = AtomicLong(1L)

        @Volatile private var runningInstance: AirTossStreamService? = null

        fun setVolume(percent: Int): Boolean = synchronized(handleLock) {
            val h = activeHandle
            if (h == 0L) return false
            return runCatching {
                NativeEngine.nativeSetVolume(h, volumeSeq.getAndIncrement(), percent)
                true
            }.getOrDefault(false)
        }

        fun setEq(gains: FloatArray): Boolean = synchronized(handleLock) {
            val h = activeHandle
            if (h == 0L) return false
            return runCatching {
                NativeEngine.nativeSetEq(h, gains)
                true
            }.getOrDefault(false)
        }

        fun stop(context: Context) {
            requestStopAndAwait(context, 0L)
        }

        fun requestStopAndAwait(context: Context, timeoutMs: Long = 12_000L): Boolean {
            val inst = runningInstance
            return if (inst != null) {
                inst.stopSync(timeoutMs)
            } else {
                context.stopService(Intent(context, AirTossStreamService::class.java))
                true
            }
        }
    }

    private lateinit var capture: AudioCaptureManager
    private var wakeLock: PowerManager.WakeLock? = null
    private var wifiLock: WifiManager.WifiLock? = null
    @Volatile private var mediaProjection: MediaProjection? = null
    @Volatile private var projectionCallback: MediaProjection.Callback? = null
    private val mainHandler = Handler(Looper.getMainLooper())
    private var engineHandle: Long = 0L
    @Volatile private var pendingStartId: Int = -1
    private val captureFailed = AtomicBoolean(false)
    @Volatile private var projectionEnded: Boolean = false
    @Volatile private var sessionStreaming: Boolean = false
    private val lastSignalAt = AtomicLong(0L)
    private val engineEpoch = AtomicLong(0L)
    private val releaseScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val lastWarnLogAt = java.util.concurrent.ConcurrentHashMap<String, Long>()
    @Volatile private var retryTask: Runnable? = null
    @Volatile private var handoffTask: Runnable? = null

    override fun onCreate() {
        super.onCreate()
        runningInstance = this
        capture = AudioCaptureManager(this)
        ensureChannel()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val app = application as AirTossApp
        if (intent?.action == ACTION_STOP) {
            requestStopAndAwait(app, 10_000L)
            stopSelfResult(startId)
            return START_NOT_STICKY
        }

        val deviceId = intent?.getStringExtra(EXTRA_DEVICE_ID)
        val device = app.allDevices().firstOrNull { it.id == deviceId }
        if (device == null || intent == null) {
            app.clearHandoff()
            if (deviceId != null) {
                app.updateState { it.copy(lastError = "所选音箱已离线，请刷新设备列表后重试。") }
            }
            requestStopAndAwait(app, 10_000L)
            stopSelfResult(startId)
            return START_NOT_STICKY
        }

        cancelScheduledTasks()
        pendingStartId = startId
        val force = intent.getBooleanExtra(EXTRA_FORCE, true)
        val projectionMode = intent.action == ACTION_START_PROJECTION
        try {
            startForegroundCompat(device.name, isProjection = projectionMode)
            val projection = if (projectionMode) {
                val code = intent.getIntExtra(EXTRA_RESULT_CODE, 0)
                @Suppress("DEPRECATION")
                val data = intent.getParcelableExtra<Intent>(EXTRA_RESULT_DATA)
                if (data == null) throw IllegalStateException("系统音频捕获授权数据缺失，请重新授权")
                val manager = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
                checkNotNull(manager.getMediaProjection(code, data)) {
                    "系统音频捕获授权已失效，请重新连接授权"
                }
            } else {
                null
            }
            pipeline.execute {
                if (pendingStartId != startId) {
                    runCatching { projection?.stop() }
                    return@execute
                }
                val mode = if (projectionMode) CaptureMode.MEDIA_PROJECTION else CaptureMode.SHIZUKU_SUBMIX
                startPipeline(app, device, mode, projection, force, startId, attempt = 0, isRetry = false)
            }
        } catch (e: Exception) {
            pendingStartId = -1
            app.clearHandoff()
            val detail = (e.message ?: e.javaClass.simpleName).trim().take(180)
            val label = if (projectionMode) "系统音频捕获" else "Shizuku 音频捕获"
            app.log("无法启动${label}：$detail")
            app.updateState {
                it.copy(
                    connecting = false,
                    active = false,
                    nativeStreaming = false,
                    status = "未连接",
                    lastError = detail,
                    systemCaptureRetryDeviceId = null
                )
            }
            pipeline.execute {
                stopStreamingInternal(app, resetPending = false)
                stopSelfResult(startId)
            }
        }
        return START_NOT_STICKY
    }


    private fun requestStopInternal(app: AirTossApp) {
        pendingStartId = -1
        cancelScheduledTasks()
        releaseScope.coroutineContext.cancelChildren()
        app.clearHandoff()
        stopStreamingInternal(app, resetPending = true)
    }

    private fun stopSync(timeoutMs: Long): Boolean {
        val app = application as AirTossApp
        pendingStartId = -1
        cancelScheduledTasks()
        releaseScope.coroutineContext.cancelChildren()
        app.clearHandoff()
        if (Thread.currentThread().name == PIPELINE_THREAD_NAME || timeoutMs == 0L) {
            pipeline.execute {
                stopStreamingInternal(app, resetPending = true)
                stopSelf()
            }
            return true
        }
        val latch = CountDownLatch(1)
        pipeline.execute {
            try {
                stopStreamingInternal(app, resetPending = true)
            } finally {
                latch.countDown()
            }
        }
        return try {
            val ok = latch.await(timeoutMs, TimeUnit.MILLISECONDS)
            if (ok) stopSelf()
            ok
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
            false
        }
    }

    private fun cancelScheduledTasks() {
        retryTask?.let { mainHandler.removeCallbacks(it) }
        retryTask = null
        handoffTask?.let { mainHandler.removeCallbacks(it) }
        handoffTask = null
    }

    private fun startPipeline(
        app: AirTossApp,
        device: HomePodDevice,
        mode: CaptureMode,
        projection: MediaProjection?,
        force: Boolean,
        startId: Int,
        attempt: Int,
        isRetry: Boolean
    ) {
        if (pendingStartId != startId) {
            if (!isRetry) runCatching { projection?.stop() }
            return
        }
        stopEngineSession()

        if (!isRetry) {
            stopCaptureAndProjectionOnly()
            captureFailed.set(false)
            projectionEnded = false
            mediaProjection = projection
            registerProjectionCallback(app, projection, startId)
            acquireLocks()
            lastSignalAt.set(0L)
            val latencyMs = app.streamState.value.latencyMs.coerceIn(0, 2000)
            app.updateState {
                it.copy(
                    connecting = true,
                    active = false,
                    nativeStreaming = false,
                    status = "正在连接 ${device.name}…",
                    currentDeviceId = device.id,
                    currentDeviceName = device.name,
                    activeCaptureMode = mode,
                    appliedLatencyMs = latencyMs,
                    localQueueMs = null,
                    capturedFrames = 0,
                    sentPackets = 0,
                    hasAudioSignal = false,
                    hasRecentAudio = false,
                    sourceMediaMuted = false,
                    underruns = 0,
                    retransmits = 0,
                    retryAttempt = 0,
                    lastError = null,
                    systemCaptureHint = null,
                    systemCaptureRetryDeviceId = null,
                    phase = null
                )
            }
            app.log("开始连接 ${device.name}（${mode.label}）")
            try {
                if (mode == CaptureMode.SHIZUKU_SUBMIX) {
                    capture.startShizukuCapture(48_000, 2, ::onPcm) { msg ->
                        onCaptureError(app, startId, msg)
                    }
                } else {
                    checkNotNull(projection) { "缺少系统音频捕获授权" }
                    capture.startMediaProjectionCapture(projection, 48_000, 2, ::onPcm) { msg ->
                        onCaptureError(app, startId, msg)
                    }
                }
            } catch (cause: Exception) {
                captureFailed.set(true)
                app.clearHandoff()
                val label = if (mode == CaptureMode.SHIZUKU_SUBMIX) "Shizuku" else "系统音频捕获"
                val detail = (cause.message ?: cause.javaClass.simpleName).trim().take(180)
                app.log("$label 初始化失败：$detail")
                app.updateState {
                    it.copy(
                        connecting = false,
                        active = false,
                        nativeStreaming = false,
                        status = "未连接",
                        lastError = "$label 无法启动：$detail",
                        systemCaptureRetryDeviceId = if (mode == CaptureMode.SHIZUKU_SUBMIX) device.id else null
                    )
                }
                stopStreamingInternal(app, resetPending = true)
                stopSelfResult(startId)
                return
            }
            scheduleHandoffWatchdog(app, startId)
        } else {
            if (!capture.isCaptureThreadAlive() || projectionEnded || captureFailed.get()) {
                app.clearHandoff()
                failSession(app, startId, "音频采集已中断，请重新连接", device, mode)
                return
            }
            app.log("重试连接 ${device.name}（第 $attempt/$MAX_RETRIES 次）")
        }

        if (pendingStartId != startId || captureFailed.get() || projectionEnded) {
            app.clearHandoff()
            return
        }

        startNativeSession(app, device, mode, projection, force, startId, attempt)
    }

    private fun startNativeSession(
        app: AirTossApp,
        device: HomePodDevice,
        mode: CaptureMode,
        projection: MediaProjection?,
        force: Boolean,
        startId: Int,
        attempt: Int
    ) {
        val myEpoch = engineEpoch.incrementAndGet()
        val nativeStreamingSeen = AtomicBoolean(false)
        val peersArr = JSONArray()
        val endpoints = if (device.members.isNotEmpty()) device.members else listOf(
            com.airtoss.android.model.MemberEndpoint(device.name, device.host, device.port, device.deviceId)
        )
        for (m in endpoints) {
            val obj = JSONObject().put("host", m.host).put("port", m.port)
            if (device.codecs.isNotEmpty()) obj.put("codecs", JSONArray(device.codecs))
            if (m.deviceId.isNotEmpty()) {
                app.credentialStore.loadHomePodCredentials(m.deviceId)?.let { credStr ->
                    runCatching { obj.put("credentials", JSONObject(credStr)) }
                }
            }
            peersArr.put(obj)
        }

        val senderId = app.credentialStore.getOrCreateString("android_sender_id") {
            val b = ByteArray(6)
            java.security.SecureRandom().nextBytes(b)
            b[0] = ((b[0].toInt() and 0xFE) or 0x02).toByte()
            b.joinToString(":") { "%02X".format(it) }
        }

        val latencyMs = app.streamState.value.latencyMs.coerceIn(0, 2000)
        val config = JSONObject()
            .put("peers", peersArr)
            .put("latency_ms", latencyMs)
            .put("setup_timeout_ms", 12_000)
            .put("fade_ms", 100)
            .put("gain", 1.0)
            .put("sample_rate", 48_000)
            .put("timing", "ntp")
            .put("force_takeover", force && attempt == 0)
            .put("sender_id", senderId)
        if (device.groupId.isNotEmpty()) config.put("group_id", device.groupId)

        val handle = runCatching {
            NativeEngine.nativeStartSession(config.toString(), object : EngineCallback {
                override fun onEvent(json: String) {
                    if (engineEpoch.get() != myEpoch || pendingStartId != startId) return
                    val obj = runCatching { JSONObject(json) }.getOrNull() ?: return
                    val kind = obj.optString("event")
                    handleEngineEvent(app, obj)
                    when (kind) {
                        "streaming" -> {
                            sessionStreaming = true
                            nativeStreamingSeen.set(true)
                            maybeConsumeHandoff(app, device, startId)
                        }
                        "transport_metrics", "capture_metrics" -> {
                            app.updateState { st ->
                                val recent = st.active && SystemClock.elapsedRealtime() - lastSignalAt.get() < 3_000L
                                st.copy(
                                    hasRecentAudio = recent,
                                    status = if (st.active) (if (recent) "正在播放" else "已连接 · 等待声音") else st.status
                                )
                            }
                            maybeConsumeHandoff(app, device, startId)
                        }
                        "error", "stopped" -> {
                            pipeline.execute {
                                if (engineEpoch.get() != myEpoch || pendingStartId != startId) return@execute
                                val code = obj.optString("code", "")
                                val msg = obj.optString("message", code)
                                if (attempt < MAX_RETRIES && StreamErrorMapper.isRetryable(msg, code)) {
                                    scheduleRetry(app, device, mode, projection, force, startId, attempt + 1)
                                } else {
                                    handleTerminalFailure(app, startId, code, msg, device, mode)
                                }
                            }
                        }
                    }
                }
            })
        }.getOrElse { t ->
            Log.e(TAG, "nativeStartSession failed", t)
            0L
        }

        if (handle == 0L) {
            if (attempt < MAX_RETRIES && pendingStartId == startId) {
                scheduleRetry(app, device, mode, projection, force, startId, attempt + 1)
            } else {
                failSession(app, startId, "音频引擎启动失败，请重试", device, mode)
            }
            return
        }

        synchronized(handleLock) {
            if (engineEpoch.get() == myEpoch && pendingStartId == startId) {
                engineHandle = handle
                activeHandle = handle
                runCatching { NativeEngine.nativeSetEq(handle, app.streamState.value.eqGains) }
            }
        }
    }

    private fun scheduleRetry(
        app: AirTossApp,
        device: HomePodDevice,
        mode: CaptureMode,
        projection: MediaProjection?,
        force: Boolean,
        activeStartId: Int,
        nextAttempt: Int
    ) {
        retryTask?.let { mainHandler.removeCallbacks(it) }
        stopEngineSession()
        sessionStreaming = false
        val delayMs = if (nextAttempt == 1) 2_000L else 4_000L
        app.updateState {
            it.copy(
                connecting = true,
                active = false,
                nativeStreaming = false,
                status = "连接中断，${delayMs / 1000} 秒后重试…",
                retryAttempt = nextAttempt,
                lastError = null
            )
        }
        app.log("推流会话中断，${delayMs / 1000} 秒后自动重试（${nextAttempt}/$MAX_RETRIES）")
        val r = Runnable {
            retryTask = null
            pipeline.execute {
                if (pendingStartId == activeStartId) {
                    startPipeline(app, device, mode, projection, force, activeStartId, attempt = nextAttempt, isRetry = true)
                }
            }
        }
        retryTask = r
        mainHandler.postDelayed(r, delayMs)
    }

    private fun scheduleHandoffWatchdog(app: AirTossApp, activeStartId: Int) {
        handoffTask?.let { mainHandler.removeCallbacks(it) }
        if (app.peekPendingHandoff() == null) return
        val r = Runnable {
            handoffTask = null
            pipeline.execute {
                if (pendingStartId != activeStartId || app.peekPendingHandoff() == null) return@execute
                app.clearHandoff()
                app.log("接力取消：25 秒内未检测到可传输的声音，原设备不被强制释放")
                app.updateState {
                    it.copy(
                        lastError = "接力未完成：未捕获到手机声音。请检查音乐是否在播放、媒体流是否静音后重试",
                        systemCaptureRetryDeviceId = if (it.activeCaptureMode == CaptureMode.SHIZUKU_SUBMIX) it.currentDeviceId else null
                    )
                }
            }
        }
        handoffTask = r
        mainHandlerPostDelayed(r, HANDOFF_SIGNAL_TIMEOUT_MS)
    }

    private fun mainHandlerPostDelayed(r: Runnable, delayMs: Long) {
        mainHandler.postDelayed(r, delayMs)
    }

    private fun maybeConsumeHandoff(app: AirTossApp, device: HomePodDevice, activeStartId: Int) {
        if (pendingStartId != activeStartId) return
        app.peekPendingHandoff() ?: return
        val st = app.streamState.value
        val ready = HandoffReleaseRules.isReleaseReady(
            sessionStreaming,
            st.active,
            st.sentPackets,
            st.capturedFrames,
            lastSignalAt.get(),
            SystemClock.elapsedRealtime(),
            captureFailed.get(),
            projectionEnded
        )
        if (!ready) return
        val consumed = app.consumeHandoffFor(device.id) ?: return
        handoffTask?.let { mainHandler.removeCallbacks(it) }
        handoffTask = null
        dispatchHandoffRelease(app, consumed, device.id, activeStartId)
    }

    private fun dispatchHandoffRelease(app: AirTossApp, request: HandoffRequest, deviceId: String, activeStartId: Int) {
        val source = request.source
        val sourceReceiverId = request.sourceReceiverId
        val expectedEpoch = engineEpoch.get()
        app.log("手机音频已确认有声并开始推流，通知 ${source.name} 停止原播放")
        if (source.token.isBlank() || source.host.isBlank()) {
            app.log("本机没有 ${source.name} 的反向控制令牌；本机已开始播放，若原设备未自动停止请手动断开")
            return
        }
        releaseScope.launch {
            val body = JSONObject().put("receiver_id", sourceReceiverId)
            try {
                val resp = app.lanPeers.post(source, "/v1/handoff-release", body, app.savedLanPeers())
                if (engineEpoch.get() != expectedEpoch || pendingStartId != activeStartId) return@launch
                val remoteStillPlaying = resp?.optJSONObject("state")?.let { rs ->
                    rs.optBoolean("streaming", rs.optBoolean("active", false))
                } ?: false
                if (remoteStillPlaying) {
                    app.log("警告：${source.name} 回报仍在播放，可能未完全释放")
                } else {
                    app.log("原设备 ${source.name} 已确认释放播放，接力完成")
                }
            } catch (e: Exception) {
                app.log("通知 ${source.name} 释放播放失败：${e.message ?: e.javaClass.simpleName}（请手动断开原设备）")
            }
        }
    }

    private fun onCaptureError(app: AirTossApp, activeStartId: Int, message: String) {
        captureFailed.set(true)
        pipeline.execute {
            if (pendingStartId != activeStartId) return@execute
            app.clearHandoff()
            app.log(message)
            app.updateState {
                it.copy(
                    lastError = message,
                    systemCaptureRetryDeviceId = if (it.activeCaptureMode == CaptureMode.SHIZUKU_SUBMIX) it.currentDeviceId else null
                )
            }
            requestStopInternal(app)
            stopSelfResult(activeStartId)
        }
    }

    private fun handleTerminalFailure(
        app: AirTossApp,
        activeStartId: Int,
        code: String,
        rawMessage: String,
        device: HomePodDevice,
        mode: CaptureMode
    ) {
        val friendly = StreamErrorMapper.friendlyMessage(rawMessage, code)
        app.clearHandoff()
        app.log("连接失败：$friendly")
        app.updateState {
            it.copy(
                connecting = false,
                active = false,
                nativeStreaming = false,
                status = "未连接",
                lastError = friendly,
                systemCaptureRetryDeviceId = if (mode == CaptureMode.SHIZUKU_SUBMIX && it.systemCaptureRetryDeviceId != null) it.systemCaptureRetryDeviceId else null
            )
        }
        requestStopInternal(app)
        stopSelfResult(activeStartId)
        app.updateState { it.copy(lastError = friendly, status = "未连接", active = false, connecting = false) }
    }

    private fun failSession(app: AirTossApp, activeStartId: Int, message: String, device: HomePodDevice, mode: CaptureMode) {
        handleTerminalFailure(app, activeStartId, "", message, device, mode)
    }


    private fun onPcm(bytes: ByteArray, length: Int) {
        synchronized(handleLock) {
            val h = engineHandle
            if (h != 0L && activeHandle == h) {
                runCatching { NativeEngine.nativePushPcm16(h, bytes, length, 48_000, 2) }
            }
        }
        var peak = 0
        var i = 0
        while (i + 1 < length) {
            val s = ((bytes[i + 1].toInt() shl 8) or (bytes[i].toInt() and 0xFF)).toShort().toInt()
            val abs = if (s < 0) -s else s
            if (abs > peak) peak = abs
            if (peak >= SIGNAL_THRESHOLD) break
            i += 2
        }
        if (peak >= SIGNAL_THRESHOLD) {
            lastSignalAt.set(SystemClock.elapsedRealtime())
            val app = applicationContext as? AirTossApp
            if (app != null && !app.streamState.value.hasAudioSignal) {
                app.updateState { it.copy(hasAudioSignal = true) }
            }
        }
    }

    private fun handleEngineEvent(app: AirTossApp, obj: JSONObject) {
        try {
            when (obj.optString("event")) {
                "streaming" -> {
                    sessionStreaming = true
                    app.log("AirPlay 2 推流会话已建立（NTP）")
                    app.updateState {
                        it.copy(
                            active = true,
                            connecting = false,
                            nativeStreaming = true,
                            status = if (it.hasRecentAudio) "正在播放" else "已连接 · 等待声音",
                            phase = "streaming",
                            retryAttempt = 0
                        )
                    }
                    updateOngoingNotification("正在推流 · ${app.streamState.value.currentDeviceName.orEmpty()}")
                }
                "phase" -> {
                    val p = obj.optString("phase")
                    if (p.isNotBlank()) {
                        val changed = app.streamState.value.phase != p
                        app.updateState { it.copy(phase = p) }
                        if (changed && p != "starting") app.log("连接阶段：${StreamErrorMapper.phaseLabel(p)}")
                    }
                }
                "negotiated" -> {
                    val rate = obj.optInt("sample_rate", 0)
                    val codec = obj.optString("codec", "pcm").uppercase()
                    if (app.streamState.value.phase != "negotiated") {
                        app.updateState { it.copy(phase = "negotiated") }
                        app.log("音频流协商完成（$codec · ${rate} Hz）")
                    }
                }
                "device_volume" -> {
                    val available = obj.optBoolean("available", true)
                    if (available && obj.has("volume") && !obj.isNull("volume")) {
                        val v = obj.optDouble("volume", Double.NaN)
                        if (!v.isNaN() && v.isFinite()) {
                            val status = obj.optString("status", "")
                            app.updateState {
                                it.copy(
                                    volume = v.toInt().coerceIn(0, 100),
                                    volumeConfirmed = status != "unconfirmed"
                                )
                            }
                        }
                    }
                }
                "volume" -> {
                    val v = if (obj.has("reported_percent")) obj.optDouble("reported_percent", Double.NaN) else obj.optDouble("volume", Double.NaN)
                    if (!v.isNaN() && v.isFinite()) {
                        app.updateState { it.copy(volume = v.toInt().coerceIn(0, 100), volumeConfirmed = true) }
                    }
                }
                "capture_metrics" -> {
                    val m = obj.optJSONObject("metrics") ?: return
                    val p95 = m.optDouble("capture_to_send_p95_ms", Double.NaN).takeIf { it.isFinite() }
                    val underruns = m.optLong("real_underruns", m.optLong("underrun_packets", 0L))
                    val audio = getSystemService(AudioManager::class.java)
                    val mediaMuted = audio?.isStreamMute(AudioManager.STREAM_MUSIC) == true
                    updateStateMetric(app, p95, underruns, m.optLong("capture_frames", 0L), mediaMuted)
                }
                "transport_metrics" -> {
                    val members = obj.optJSONArray("members")
                    var rx = 0L
                    var sent = Long.MAX_VALUE
                    if (members != null && members.length() > 0) {
                        for (i in 0 until members.length()) {
                            val media = members.optJSONObject(i)?.optJSONObject("media")
                            rx += media?.optLong("retransmits_sent") ?: 0L
                            sent = minOf(sent, media?.optLong("packets_sent") ?: 0L)
                        }
                    }
                    app.updateState {
                        it.copy(
                            retransmits = rx,
                            sentPackets = if (sent == Long.MAX_VALUE) it.sentPackets else sent
                        )
                    }
                }
                "warning" -> {
                    val code = obj.optString("code", "warning")
                    val now = SystemClock.elapsedRealtime()
                    val prev = lastWarnLogAt[code] ?: 0L
                    if (now - prev > 20_000L) {
                        lastWarnLogAt[code] = now
                        val text = if (code == "sender_late_recovered") "发送调度抖动已自动恢复" else "音频链路出现短暂波动，正在自动恢复"
                        app.log(text)
                    }
                }
            }
        } catch (_: Exception) {
        }
    }

    private fun updateStateMetric(app: AirTossApp, p95: Double?, underruns: Long, frames: Long, mediaMuted: Boolean) {
        app.updateState { st ->
            st.copy(
                localQueueMs = p95 ?: st.localQueueMs,
                underruns = underruns,
                capturedFrames = frames,
                sourceMediaMuted = st.activeCaptureMode == CaptureMode.SHIZUKU_SUBMIX && mediaMuted
            )
        }
    }

    private fun stopEngineSession() {
        engineEpoch.incrementAndGet()
        sessionStreaming = false
        val h = synchronized(handleLock) {
            val old = engineHandle
            engineHandle = 0L
            if (activeHandle == old) activeHandle = 0L
            old
        }
        if (h != 0L) {
            runCatching { NativeEngine.nativeStopSession(h) }
        }
    }

    private fun stopCaptureAndProjectionOnly() {
        runCatching { capture.stop() }
        val proj = mediaProjection
        mediaProjection = null
        val cb = projectionCallback
        projectionCallback = null
        if (proj != null && cb != null) {
            runCatching { proj.unregisterCallback(cb) }
        }
        runCatching { proj?.stop() }
    }

    private fun registerProjectionCallback(app: AirTossApp, projection: MediaProjection?, startId: Int) {
        if (projection == null) return
        val callback = object : MediaProjection.Callback() {
            override fun onStop() {
                if (mediaProjection !== projection) return
                projectionEnded = true
                app.log("系统音频捕获已被系统或用户结束")
                pipeline.execute {
                    if (mediaProjection !== projection) return@execute
                    app.clearHandoff()
                    val retryDev = app.streamState.value.currentDeviceId
                    requestStopInternal(app)
                    app.updateState {
                        it.copy(
                            lastError = "系统音频捕获已停止，请重新授权。",
                            systemCaptureRetryDeviceId = null
                        )
                    }
                    stopSelfResult(startId)
                }
            }

            override fun onCapturedContentResize(width: Int, height: Int) {
                if (Build.VERSION.SDK_INT < Build.VERSION_CODES.UPSIDE_DOWN_CAKE) return
                if (mediaProjection !== projection || width <= 0 || height <= 0) return
                val bounds = getSystemService(WindowManager::class.java).maximumWindowMetrics.bounds
                val screenW = bounds.width()
                val screenH = bounds.height()
                val capLong = maxOf(width, height)
                val capShort = minOf(width, height)
                val screenLong = maxOf(screenW, screenH)
                val screenShort = minOf(screenW, screenH)
                if (screenLong > 0 && screenShort > 0 &&
                    (capLong < screenLong * 0.85 || capShort < screenShort * 0.85)
                ) {
                    val hint = "当前可能只共享了单个应用（${width}×${height}），如需全部声音请选择「共享整个屏幕」。"
                    app.updateState { it.copy(systemCaptureHint = hint) }
                    app.log(hint)
                }
            }
        }
        projectionCallback = callback
        projection.registerCallback(callback, mainHandler)
    }

    private fun stopStreamingInternal(app: AirTossApp, resetPending: Boolean) {
        if (resetPending) pendingStartId = -1
        cancelScheduledTasks()
        releaseScope.coroutineContext.cancelChildren()
        stopCaptureAndProjectionOnly()
        stopEngineSession()
        releaseLocks()
        app.updateState {
            it.copy(
                connecting = false,
                active = false,
                nativeStreaming = false,
                status = "未连接",
                currentDeviceId = null,
                currentDeviceName = null,
                activeCaptureMode = null,
                appliedLatencyMs = null,
                volumeConfirmed = false,
                localQueueMs = null,
                capturedFrames = 0,
                sentPackets = 0,
                hasAudioSignal = false,
                hasRecentAudio = false,
                sourceMediaMuted = false,
                underruns = 0,
                retransmits = 0,
                retryAttempt = 0,
                systemCaptureHint = null,
                phase = null
            )
        }
    }

    private fun acquireLocks() {
        runCatching {
            val pm = getSystemService(Context.POWER_SERVICE) as PowerManager
            wakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "AirToss::StreamWakeLock").apply {
                setReferenceCounted(false)
                acquire()
            }
        }
        runCatching {
            val wm = applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
            val mode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                WifiManager.WIFI_MODE_FULL_LOW_LATENCY
            } else {
                @Suppress("DEPRECATION")
                WifiManager.WIFI_MODE_FULL_HIGH_PERF
            }
            wifiLock = wm.createWifiLock(mode, "AirToss::WifiLock").apply {
                setReferenceCounted(false)
                acquire()
            }
        }
    }

    private fun releaseLocks() {
        runCatching { if (wakeLock?.isHeld == true) wakeLock?.release() }
        wakeLock = null
        runCatching { if (wifiLock?.isHeld == true) wifiLock?.release() }
        wifiLock = null
    }

    private fun startForegroundCompat(deviceName: String, isProjection: Boolean) {
        val openIntent = PendingIntent.getActivity(
            this, 0, Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
        val stopIntent = PendingIntent.getService(
            this, 1, Intent(this, AirTossStreamService::class.java).setAction(ACTION_STOP),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
        val notif = buildNotification("正在通过 AirPlay 2 投送音频 · $deviceName", openIntent, stopIntent)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val type = if (isProjection) {
                ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION
            } else {
                ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK
            }
            startForeground(NOTIFICATION_ID, notif, type)
        } else {
            startForeground(NOTIFICATION_ID, notif)
        }
    }

    private fun updateOngoingNotification(text: String) {
        runCatching {
            val nm = getSystemService(NotificationManager::class.java) ?: return
            val openIntent = PendingIntent.getActivity(
                this, 0, Intent(this, MainActivity::class.java),
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
            )
            val stopIntent = PendingIntent.getService(
                this, 1, Intent(this, AirTossStreamService::class.java).setAction(ACTION_STOP),
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
            )
            nm.notify(NOTIFICATION_ID, buildNotification(text, openIntent, stopIntent))
        }
    }

    private fun buildNotification(text: String, contentIntent: PendingIntent, stopIntent: PendingIntent): Notification =
        NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_notification_wave)
            .setContentTitle("AirToss · 音频投送")
            .setContentText(text)
            .setContentIntent(contentIntent)
            .setOngoing(true)
            .addAction(0, "断开", stopIntent)
            .build()

    private fun ensureChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val nm = getSystemService(NotificationManager::class.java)
            nm.createNotificationChannel(NotificationChannel(CHANNEL_ID, "AirToss 音频投送", NotificationManager.IMPORTANCE_LOW))
        }
    }

    override fun onDestroy() {
        if (runningInstance === this) runningInstance = null
        pendingStartId = -1
        engineEpoch.incrementAndGet()
        cancelScheduledTasks()
        releaseScope.coroutineContext.cancelChildren()
        runCatching { capture.stop() }
        pipeline.execute { stopEngineSession() }
        releaseLocks()
        super.onDestroy()
    }
}
