package com.airtoss.android.model

data class HomePodDevice(
    val id: String,
    val name: String,
    val host: String,
    val port: Int = 7000,
    val model: String = "",
    val deviceId: String = "",
    val busy: Boolean = false,
    val isStereo: Boolean = false,
    val isManual: Boolean = false,
    val members: List<MemberEndpoint> = emptyList(),
    val groupId: String = "",
    val codecs: List<Int> = emptyList()
)

data class MemberEndpoint(
    val name: String,
    val host: String,
    val port: Int = 7000,
    val deviceId: String = ""
)

enum class CaptureMode(val label: String) {
    SHIZUKU_SUBMIX("Shizuku 内录（免弹窗）"),
    MEDIA_PROJECTION("系统音频捕获（系统授权）")
}

object DeviceIdentity {
    fun normalize(id: String?): String =
        id.orEmpty().filter { it.isLetterOrDigit() }.lowercase()

    fun matches(a: String?, b: String?): Boolean {
        val na = normalize(a)
        val nb = normalize(b)
        return na.isNotEmpty() && na == nb
    }
}

data class EqPreset(
    val name: String,
    val gains11: FloatArray
) {
    companion object {
        val FREQ_LABELS = listOf("前级", "32", "64", "125", "250", "500", "1k", "2k", "4k", "8k", "16k")

        val PRESETS: List<EqPreset> = listOf(
            EqPreset("平直", floatArrayOf(0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f)),
            EqPreset("低音增强", floatArrayOf(-2f, 4f, 5f, 3.5f, 1.5f, 0f, 0f, 0f, 0f, 0f, 0f)),
            EqPreset("人声突出", floatArrayOf(-1f, -1.5f, -1f, 0f, 1.5f, 3f, 3.5f, 2f, 0.5f, 0f, -0.5f)),
            EqPreset("明亮高音", floatArrayOf(-1.5f, 0f, 0f, 0f, 0f, 0f, 0.5f, 1.5f, 3f, 4f, 3.5f)),
            EqPreset("柔和高音", floatArrayOf(0f, 0f, 0f, 0f, 0f, 0f, -0.5f, -1.5f, -2.5f, -3.5f, -4f)),
            EqPreset("低音收敛", floatArrayOf(0f, -5f, -4f, -2.5f, -1f, 0f, 0f, 0f, 0f, 0f, 0f))
        )

        fun clamp(values: FloatArray): FloatArray {
            val out = FloatArray(11)
            for (i in 0 until 11) {
                val raw = if (i < values.size) values[i] else 0f
                out[i] = if (raw.isFinite()) raw.coerceIn(-12f, 12f) else 0f
            }
            return out
        }
    }
}

data class StreamUiState(
    val active: Boolean = false,
    val connecting: Boolean = false,
    val status: String = "未连接",
    val currentDeviceId: String? = null,
    val currentDeviceName: String? = null,
    val latencyMs: Int = 240,
    val volume: Int = 50,
    val volumeConfirmed: Boolean = false,
    val captureMode: CaptureMode = if (com.airtoss.android.BuildConfig.HAS_SHIZUKU) CaptureMode.SHIZUKU_SUBMIX else CaptureMode.MEDIA_PROJECTION,
    val activeCaptureMode: CaptureMode? = null,
    val appliedLatencyMs: Int? = null,
    val shizukuAvailable: Boolean = false,
    val shizukuGranted: Boolean = false,
    val lastError: String? = null,
    /** Hint shown when system capture appears to cover only a single app instead of the whole screen. */
    val systemCaptureHint: String? = null,
    val systemCaptureRetryDeviceId: String? = null,
    val localQueueMs: Double? = null,
    val capturedFrames: Long = 0,
    val sentPackets: Long = 0,
    val hasAudioSignal: Boolean = false,
    val sourceMediaMuted: Boolean = false,
    val underruns: Long = 0,
    val retransmits: Long = 0,
    val logs: List<String> = emptyList(),
    val eqGains: FloatArray = FloatArray(11),
    val pinPromptDevice: Pair<String, String>? = null,
    val phase: String? = null,
    val hasRecentAudio: Boolean = false,
    val retryAttempt: Int = 0,
    val nativeStreaming: Boolean = false
)

data class LanPairedClient(
    val clientId: String,
    val name: String,
    val platform: String,
    val tokenHashHex: String
)

data class LanSavedPeer(
    val deviceId: String,
    val name: String,
    val platform: String,
    val host: String,
    val port: Int,
    val token: String
)

data class LanPeerUi(
    val deviceId: String,
    val name: String,
    val platform: String,
    val host: String,
    val port: Int,
    val paired: Boolean,
    val online: Boolean,
    val active: Boolean = false,
    val status: String = "未配对",
    val currentReceiverId: String? = null,
    val currentReceiverName: String? = null,
    val volume: Int? = null,
    val latencyMs: Int = 240,
    val canConnect: Boolean = false,
    val liveLatency: Boolean = false,
    val canRequestConnect: Boolean = false,
    val streaming: Boolean = active,
    val packetsSent: Long = 0L,
    val handoffReleaseOnReady: Boolean = false,
    val lastStateAtMs: Long = 0L
)
