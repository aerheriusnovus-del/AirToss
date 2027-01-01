package com.airtoss.android.service

internal object StreamErrorMapper {
    fun phaseLabel(phase: String): String = when (phase) {
        "info" -> "读取音箱信息"
        "authenticate" -> "验证音箱身份"
        "authenticated" -> "身份验证完成"
        "setup_session" -> "建立 AirPlay 会话"
        "setup_audio" -> "协商音频流参数"
        "streaming" -> "推流已启动"
        else -> phase
    }

    fun friendlyMessage(rawMessage: String, code: String = ""): String {
        val lower = (rawMessage + " " + code).lowercase()
        return when {
            code == "invalid_config" || "invalid config" in lower -> "音频参数配置无效：${rawMessage.take(80)}"
            code == "speaker_busy" || "speaker_busy" in lower -> "音箱正被其他设备占用"
            code == "authentication" || code == "authentication_failed" ||
                "authentication" in lower || "srp" in lower || "pair-verify" in lower || "pairing" in lower ->
                "HomePod 认证失败。请在音箱详情中尝试 PIN 配对，或改用临时连接"
            "peer closed" in lower || "connection reset" in lower || "broken pipe" in lower ->
                "音箱断开了连接（可能被其他设备接管或网络切换）"
            "read timeout" in lower || "read_timeout" in lower || "write timeout" in lower || "timed out" in lower ->
                "与 HomePod 的通信超时，请确认 Wi-Fi 信号与音箱在线状态"
            "refused" in lower || "connect " in lower && "timeout" in lower -> "无法连接到 HomePod，请确认音箱在线且处于同一网络"
            code == "cancelled" || "session cancelled" in lower -> "已取消连接"
            "audio_record" in lower || "remote_submix" in lower || "capture" in lower -> rawMessage.take(140)
            else -> rawMessage.ifBlank { "未知连接错误" }.take(140)
        }
    }

    fun isRetryable(rawMessage: String, code: String): Boolean {
        if (code == "invalid_config" || code == "authentication_failed" || code == "authentication") return false
        val lower = code.lowercase() + " " + rawMessage.lowercase()
        if ("cancelled" in lower) return false
        return listOf("peer closed", "timeout", "timed out", "connection reset", "broken pipe", "unreachable", "refused", "health", "feedback", "transport", "setup", "network", "speaker_busy")
            .any { it in lower }
    }
}
