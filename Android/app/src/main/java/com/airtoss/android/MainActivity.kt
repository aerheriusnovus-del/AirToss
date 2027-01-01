package com.airtoss.android

import android.Manifest
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.media.projection.MediaProjectionConfig
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.core.content.ContextCompat
import androidx.core.view.WindowCompat
import com.airtoss.android.model.CaptureMode
import com.airtoss.android.model.HomePodDevice
import com.airtoss.android.service.AirTossStreamService
import com.airtoss.android.ui.AirTossScreen
import com.airtoss.android.ui.AirTossTheme
import com.airtoss.android.ui.LocalAirColors

class MainActivity : ComponentActivity() {
    private val app by lazy { application as AirTossApp }
    private var pendingProjectionDevice: HomePodDevice? = null
    private var pendingForce = false
    private var pendingHandoff: HandoffRequest? = null

    private val shizuku by lazy {
        ShizukuAccess { available, granted ->
            app.updateState { it.copy(shizukuAvailable = available, shizukuGranted = granted) }
        }
    }

    private val notificationLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { }

    private val audioPermLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        if (granted) {
            requestProjection()
        } else {
            // Permission denied: clear the pending handoff and leave the original sender playing.
            val wasHandoff = pendingHandoff != null
            pendingProjectionDevice = null
            pendingHandoff = null
            pendingForce = false
            app.clearHandoff()
            val message = if (wasHandoff) {
                "未授予录音权限，已取消系统音频捕获授权，原设备继续播放"
            } else {
                "未授予录音权限，已取消系统音频捕获授权"
            }
            app.log(message)
            app.updateState {
                it.copy(
                    connecting = false,
                    lastError = if (wasHandoff) {
                        "需要允许录音权限才能捕获播放；原设备继续播放"
                    } else {
                        "需要允许音频权限才能捕获播放"
                    }
                )
            }
        }
    }

    private val projectionLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { result ->
        val dev = pendingProjectionDevice
        val handoff = pendingHandoff
        val force = pendingForce
        pendingProjectionDevice = null
        pendingHandoff = null
        pendingForce = false
        if (dev == null) {
            // Activity was recreated while the system dialog was open; nothing had been armed yet.
            app.clearHandoff()
            return@registerForActivityResult
        }
        val data = result.data
        if (result.resultCode == RESULT_OK && data != null) {
            if (handoff != null) {
                // Arm only after the user actually granted system capture. The service consumes the
                // request once phone capture really starts, and only then notifies the original sender.
                try {
                    checkFresh(handoff)
                    app.armHandoff(handoff)
                } catch (e: Exception) {
                    app.clearHandoff()
                    val reason = e.message ?: "接力请求已失效，请从原设备重新发起"
                    app.log("接力请求校验失败，已取消接力，原设备继续播放：$reason")
                    app.updateState { it.copy(connecting = false, lastError = "$reason（原设备继续播放）") }
                    return@registerForActivityResult
                }
            } else {
                // A normal (non-handoff) projection connect must never release the original sender.
                app.clearHandoff()
            }
            val intent = Intent(this, AirTossStreamService::class.java)
                .setAction(AirTossStreamService.ACTION_START_PROJECTION)
                .putExtra(AirTossStreamService.EXTRA_RESULT_CODE, result.resultCode)
                .putExtra(AirTossStreamService.EXTRA_RESULT_DATA, data)
                .putExtra(AirTossStreamService.EXTRA_DEVICE_ID, dev.id)
                .putExtra(AirTossStreamService.EXTRA_FORCE, force)
            try {
                startForegroundService(intent)
                app.log(
                    if (handoff != null) {
                        "已获得系统音频捕获授权，正在启动手机采集并准备接力（${dev.name}）"
                    } else {
                        "已获得系统音频捕获授权，正在启动手机采集（${dev.name}）"
                    }
                )
            } catch (e: Exception) {
                // Service could not start: nothing was captured, so never release the original sender.
                app.clearHandoff()
                val detail = e.message ?: e.javaClass.simpleName
                app.log("无法启动手机音频采集：$detail" + if (handoff != null) "，原设备继续播放" else "")
                app.updateState { it.copy(connecting = false, lastError = "无法启动手机音频采集：$detail") }
            }
        } else {
            // The system dialog was cancelled or denied: never release the original sender.
            app.clearHandoff()
            if (handoff != null) {
                app.log("已取消系统音频捕获授权，原设备继续播放")
                app.updateState {
                    it.copy(connecting = false, lastError = "已取消系统音频捕获授权，原设备继续播放")
                }
            } else {
                app.log("已取消系统音频捕获授权")
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)

        shizuku.attach()
        WindowCompat.setDecorFitsSystemWindows(window, false)

        savedInstanceState?.getString("pendingProjectionId")?.let { savedId ->
            pendingProjectionDevice = app.allDevices().firstOrNull { it.id == savedId }
            pendingForce = savedInstanceState.getBoolean("pendingForce", true)
        }

        setContent {
            val themeMode by app.themeMode.collectAsState()
            val dark = when (themeMode) {
                "light" -> false
                "dark" -> true
                else -> isSystemInDarkTheme()
            }
            val accentHex by app.accentHex.collectAsState()
            AirTossTheme(darkTheme = dark, accentHex = accentHex) {
                val palette = LocalAirColors.current
                val request by app.handoff.collectAsState()
                val remoteRequest by app.remoteConnectRequest.collectAsState()
                remoteRequest?.let { rr ->
                    AlertDialog(
                        onDismissRequest = { app.dismissRemoteConnect() },
                        title = { Text("远程连接请求") },
                        text = { Text("已配对的设备请求在这台手机上播放 " + rr.target.name + "。允许现在连接吗？") },
                        confirmButton = {
                            TextButton(onClick = {
                                app.dismissRemoteConnect()
                                connectToDevice(rr.target, rr.force)
                            }) { Text("允许连接") }
                        },
                        dismissButton = {
                            TextButton(onClick = { app.dismissRemoteConnect() }) { Text("拒绝") }
                        },
                        containerColor = palette.card,
                        titleContentColor = palette.textPrimary,
                        textContentColor = palette.textSecondary
                    )
                }
                request?.let { handoff ->
                    AlertDialog(
                        onDismissRequest = ::dismissHandoffDialog,
                        title = { Text("接力到手机") },
                        text = { Text(handoff.source.name + " 请求把 " + handoff.target.name + " 的播放接给这台手机。") },
                        confirmButton = { TextButton(onClick = { acceptHandoff(handoff) }) { Text("授权并接力") } },
                        dismissButton = { TextButton(onClick = ::dismissHandoffDialog) { Text("取消") } },
                        containerColor = palette.card,
                        titleContentColor = palette.textPrimary,
                        textContentColor = palette.textSecondary
                    )
                }
                AirTossScreen(
                    app = app,
                    onConnect = { device, force -> connectToDevice(device, force) },
                    onRetrySystemCapture = { device ->
                        app.setCaptureMode(CaptureMode.MEDIA_PROJECTION)
                        app.updateState { it.copy(lastError = null, systemCaptureRetryDeviceId = null, systemCaptureHint = null) }
                        connectToDevice(device, force = !device.busy)
                    },
                    onDisconnect = { AirTossStreamService.stop(this) },
                    onRequestShizuku = { requestShizuku() },
                    onTakeHandoff = ::acceptHandoff
                )
            }
        }
    }

    override fun onResume() {
        app.mainActivityVisible = true
        super.onResume()
        shizuku.refresh()
    }

    override fun onPause() {
        app.mainActivityVisible = false
        super.onPause()
    }

    override fun onDestroy() {
        shizuku.detach()
        super.onDestroy()
    }

    private fun requestShizuku() {
        runCatching { shizuku.request() }.onFailure { e ->
            app.updateState { it.copy(lastError = e.message) }
        }
    }

    /** User dismissed the incoming handoff dialog: nothing was armed yet, so the source keeps playing. */
    private fun dismissHandoffDialog() {
        if (app.handoff.value != null) {
            app.log("已取消接力，原设备继续播放")
        }
        app.dismissHandoff()
    }

    private fun checkFresh(request: HandoffRequest) {
        check(app.lanEnabled.value) { "局域网多端互联已关闭，接力请求已失效" }
        check(android.os.SystemClock.elapsedRealtime() - request.createdAt in 0 until AirTossApp.HANDOFF_FRESHNESS_MS) {
            "接力请求已过期，请从原设备重新发起"
        }
        check(app.savedLanPeers().any { it.deviceId.equals(request.source.deviceId, true) }) {
            "原设备配对信息已失效，请重新配对后再接力"
        }
        check(!request.requiresInboundAuthorization ||
            app.pairedClients().any { it.clientId.equals(request.source.deviceId, true) }) {
            "接力请求已过期或授权已撤销，请从原设备重新发起"
        }
    }

    private fun acceptHandoff(handoff: HandoffRequest) {
        try {
            checkFresh(handoff)
        } catch (e: Exception) {
            app.dismissHandoff()
            app.clearHandoff()
            val reason = e.message ?: "接力请求已失效，请从原设备重新发起"
            app.log("已取消接力，原设备继续播放：$reason")
            app.updateState { it.copy(lastError = "$reason（原设备继续播放）") }
            return
        }
        if (app.streamState.value.captureMode == CaptureMode.SHIZUKU_SUBMIX && app.streamState.value.shizukuGranted) {
            app.dismissHandoff()
            app.clearHandoff()
            app.armHandoff(handoff)
            connectToDevice(handoff.target, force = true)
            return
        }
        app.dismissHandoff()
        app.clearHandoff()
        pendingProjectionDevice = handoff.target
        pendingHandoff = handoff
        pendingForce = true
        if (ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED) {
            requestProjection()
        } else {
            audioPermLauncher.launch(Manifest.permission.RECORD_AUDIO)
        }
    }

    private fun requestProjection() {
        if (pendingProjectionDevice == null) return
        app.updateState { it.copy(lastError = null, systemCaptureRetryDeviceId = null, systemCaptureHint = null) }
        val manager = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as? MediaProjectionManager
        if (manager == null) {
            failProjectionRequest("系统不支持音频捕获（缺少 MediaProjection 服务）")
            return
        }
        val wholeScreenRequest = Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE
        val intent = try {
            if (wholeScreenRequest) {
                // Android 14+: explicitly ask for the entire default display. Calling the no-arg
                // createScreenCaptureIntent() on Android 17 defaults to "共享一个应用", which only
                // captures the selected app (and its audio) instead of all playback.
                manager.createScreenCaptureIntent(MediaProjectionConfig.createConfigForDefaultDisplay())
            } else {
                manager.createScreenCaptureIntent()
            }
        } catch (e: Exception) {
            failProjectionRequest("无法发起系统音频捕获授权：${e.message ?: e.javaClass.simpleName}")
            return
        }
        app.log(
            if (wholeScreenRequest) "正在请求系统音频捕获授权（共享整个屏幕）"
            else "正在请求系统音频捕获授权"
        )
        try {
            projectionLauncher.launch(intent)
        } catch (e: Exception) {
            failProjectionRequest("无法打开系统音频捕获授权弹窗：${e.message ?: e.javaClass.simpleName}")
        }
    }

    /** The system dialog could not even be shown: clear the pending handoff and keep the source playing. */
    private fun failProjectionRequest(message: String) {
        val wasHandoff = pendingHandoff != null
        pendingProjectionDevice = null
        pendingHandoff = null
        pendingForce = false
        app.clearHandoff()
        app.log(if (wasHandoff) "$message；原设备继续播放" else message)
        app.updateState {
            it.copy(
                connecting = false,
                lastError = if (wasHandoff) "$message；原设备继续播放" else message
            )
        }
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        pendingProjectionDevice?.let { outState.putString("pendingProjectionId", it.id) }
        outState.putBoolean("pendingForce", pendingForce)
    }

    private fun ensureNotificationPermission() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            notificationLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
        }
    }

    private fun connectToDevice(device: HomePodDevice, force: Boolean) {
        app.clearLocalSpeakerSwitchOnly()
        ensureNotificationPermission()
        val st = app.streamState.value
        val useShizuku = st.captureMode == CaptureMode.SHIZUKU_SUBMIX && st.shizukuGranted
        if (useShizuku) {
            // The Shizuku direct handoff path (AirTossScreen 中枢 "切到手机") arms a HandoffRequest and
            // then calls onConnect; the service consumes it only after capture starts. Normal connects
            // have nothing armed, so they never release the original sender.
            val intent = Intent(this, AirTossStreamService::class.java)
                .setAction(AirTossStreamService.ACTION_START_SHIZUKU)
                .putExtra(AirTossStreamService.EXTRA_DEVICE_ID, device.id)
                .putExtra(AirTossStreamService.EXTRA_FORCE, force)
            try {
                startForegroundService(intent)
            } catch (e: Exception) {
                app.clearHandoff()
                val detail = e.message ?: e.javaClass.simpleName
                app.log("无法启动 Shizuku 音频采集：$detail")
                app.updateState { it.copy(connecting = false, lastError = "无法启动 Shizuku 音频采集：$detail") }
            }
        } else {
            pendingHandoff = null
            pendingProjectionDevice = device
            pendingForce = force
            if (ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
                audioPermLauncher.launch(Manifest.permission.RECORD_AUDIO)
            } else {
                requestProjection()
            }
        }
    }
}
