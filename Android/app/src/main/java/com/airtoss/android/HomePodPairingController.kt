package com.airtoss.android

import com.airtoss.android.engine.NativeEngine
import com.airtoss.android.engine.PairCallback
import com.airtoss.android.model.HomePodDevice
import com.airtoss.android.security.CredentialStore
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import org.json.JSONObject
import java.util.concurrent.atomic.AtomicLong

data class HomePairUi(
    val active: Boolean = false,
    val deviceName: String = "",
    val host: String = "",
    val pinRequired: Boolean = false,
    val busy: Boolean = false,
    val message: String? = null,
    val isError: Boolean = false
)

class HomePodPairingController(
    private val store: CredentialStore,
    private val logAction: (String) -> Unit
) {
    private val _ui = MutableStateFlow(HomePairUi())
    val ui: StateFlow<HomePairUi> = _ui.asStateFlow()

    private val attempt = AtomicLong(0L)
    private val handle = AtomicLong(0L)

    fun start(device: HomePodDevice) {
        cancel(silent = true)
        val token = attempt.incrementAndGet()
        _ui.value = HomePairUi(
            active = true,
            deviceName = device.name,
            host = device.host,
            busy = true,
            message = "正在请求音箱配对，请留意音箱播报的数字"
        )
        logAction("开始配对 HomePod：${device.name}（${device.host}）")
        Thread {
            val h = NativeEngine.nativePairStart(device.host, device.port, object : PairCallback {
                override fun onEvent(json: String) {
                    if (attempt.get() != token) return
                    val obj = runCatching { JSONObject(json) }.getOrNull() ?: return
                    when (obj.optString("event")) {
                        "pin_required" -> {
                            _ui.value = HomePairUi(
                                active = true,
                                deviceName = device.name,
                                host = device.host,
                                pinRequired = true,
                                busy = false,
                                message = "HomePod 正在播报数字配对码，请输入 4–8 位数字"
                            )
                        }
                        "paired" -> {
                            val did = obj.optString("device_id").ifBlank { device.deviceId }
                            val creds = obj.optJSONObject("credentials")
                            if (did.isBlank() || creds == null) {
                                _ui.value = HomePairUi(active = false, deviceName = device.name, host = device.host, message = "配对返回数据不完整", isError = true)
                                return
                            }
                            runCatching {
                                store.saveHomePodCredentials(did, creds.toString())
                                if (device.deviceId.isNotBlank()) store.saveHomePodCredentials(device.deviceId, creds.toString())
                            }
                            logAction("${device.name} 配对成功，凭据已加密保存")
                            _ui.value = HomePairUi(active = false, deviceName = device.name, host = device.host, message = "配对成功")
                            cleanupHandle()
                        }
                        "error" -> {
                            val raw = obj.optString("message", obj.optString("code", "配对失败")).take(120)
                            logAction("${device.name} 配对失败：$raw")
                            _ui.value = HomePairUi(active = false, deviceName = device.name, host = device.host, message = "配对失败：$raw", isError = true)
                            cleanupHandle()
                        }
                    }
                }
            })
            if (attempt.get() == token) {
                handle.set(h)
                if (!_ui.value.active && h != 0L) cleanupHandle()
                if (h == 0L && _ui.value.active) {
                    _ui.value = _ui.value.copy(active = false, busy = false, pinRequired = false, message = "配对服务启动失败", isError = true)
                }
            } else {
                Thread { runCatching { NativeEngine.nativePairCancel(h) } }.apply { isDaemon = true; start() }
            }
        }.apply { isDaemon = true; name = "airtoss-hp-pair" }.start()
    }

    fun submitPin(pin: String) {
        val trimmed = pin.trim()
        require(trimmed.length in 4..8 && trimmed.all { it.isDigit() }) { "配对码应为 4–8 位数字" }
        val h = handle.get()
        require(h != 0L) { "配对会话尚未就绪，请重试" }
        _ui.value = _ui.value.copy(busy = true, pinRequired = false, message = "正在验证配对码…")
        Thread {
            runCatching { NativeEngine.nativePairSubmitPin(h, trimmed) }
        }.apply { isDaemon = true }.start()
    }

    fun cancel(silent: Boolean = false) {
        attempt.incrementAndGet()
        val h = handle.getAndSet(0L)
        if (h != 0L) {
            Thread { runCatching { NativeEngine.nativePairCancel(h) } }.apply { isDaemon = true }.start()
        }
        val prev = _ui.value
        if (prev.active || !silent) {
            _ui.value = if (silent) HomePairUi() else HomePairUi(message = "已取消配对")
        }
    }

    private fun cleanupHandle() {
        val h = handle.getAndSet(0L)
        if (h != 0L) {
            Thread { runCatching { NativeEngine.nativePairCancel(h) } }.apply { isDaemon = true }.start()
        }
    }
}
