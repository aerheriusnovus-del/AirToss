package com.airtoss.android.lan

import java.io.IOException
import java.net.ConnectException
import java.net.MalformedURLException
import java.net.NoRouteToHostException
import java.net.PortUnreachableException
import java.net.SocketTimeoutException
import java.net.UnknownHostException

internal enum class PairFailureKind { TIMEOUT, CONNECTION_REFUSED, ADDRESS, UNREACHABLE, NETWORK, UNKNOWN }

/**
 * Turns pairing transport failures and HTTP status codes into actionable Chinese messages.
 *
 * Only fixed strings and the already-validated host/port are used: server error bodies, pairing
 * PINs and tokens are never echoed into messages.
 */
internal object LanPairDiagnostics {
    private const val FIREWALL_HINT =
        "Windows 防火墙已放行 TCP 47892（可在电脑上以管理员身份运行 Ensure-LanFirewall.ps1）"

    fun classify(error: Throwable): PairFailureKind {
        val chain = causeChain(error)
        val messages = chain.mapNotNull { it.message?.lowercase() }
        if (chain.any { it is SocketTimeoutException } ||
            messages.any { it.contains("timed out") || it.contains("timeout") }
        ) {
            return PairFailureKind.TIMEOUT
        }
        if (chain.any { it is NoRouteToHostException } ||
            messages.any {
                it.contains("no route") || it.contains("unreachable") ||
                    it.contains("enetunreach") || it.contains("ehostunreach")
            }
        ) {
            return PairFailureKind.UNREACHABLE
        }
        if (messages.any { it.contains("refused") || it.contains("econnrefused") }) {
            return PairFailureKind.CONNECTION_REFUSED
        }
        if (chain.any { it is UnknownHostException || it is MalformedURLException || it is IllegalArgumentException }) {
            return PairFailureKind.ADDRESS
        }
        if (chain.any { it is ConnectException }) {
            // Android/OkHttp can surface a connect timeout as ConnectException("... after 3500ms").
            val connectMessage = chain.firstOrNull { it is ConnectException }?.message?.lowercase().orEmpty()
            return if (Regex("after \\d+\\s*(ms|s)").containsMatchIn(connectMessage)) {
                PairFailureKind.TIMEOUT
            } else {
                PairFailureKind.CONNECTION_REFUSED
            }
        }
        if (chain.any { it is PortUnreachableException }) return PairFailureKind.CONNECTION_REFUSED
        if (chain.any { it is IOException }) return PairFailureKind.NETWORK
        return PairFailureKind.UNKNOWN
    }

    fun messageForException(error: Throwable, host: String, port: Int): String {
        val target = "$host:$port"
        return when (classify(error)) {
            PairFailureKind.TIMEOUT ->
                "连接超时（$target）：请确认手机与电脑连接同一 Wi-Fi，$FIREWALL_HINT，并核对对方 IP 地址是否正确；手机开启 VPN 时请确认未拦截局域网。"
            PairFailureKind.CONNECTION_REFUSED ->
                "对方未开启 AirToss 中枢或端口未监听（$target）：请确认电脑上的 AirToss 已启动并打开「局域网中枢」，且端口为 $port。"
            PairFailureKind.ADDRESS ->
                "地址无效：请输入对方电脑的局域网 IPv4 地址（例如 192.168.1.126）和端口 47892。"
            PairFailureKind.UNREACHABLE ->
                "无法到达对方地址（$target）：请确认手机与电脑连接同一 Wi-Fi，并核对 IP 地址是否正确；若手机开启 VPN，请确认未拦截局域网。"
            PairFailureKind.NETWORK ->
                "与对方通信中断（$target）：请确认两端连接同一 Wi-Fi、对方 AirToss 中枢仍在运行，且 $FIREWALL_HINT。"
            PairFailureKind.UNKNOWN ->
                "无法连接对方（$target）：请确认两端连接同一 Wi-Fi、对方已打开「局域网中枢」，且 $FIREWALL_HINT。"
        }
    }

    private val compatHint: String
        get() = "支持协议 v${LanControlProtocol.PROTOCOL_VERSION} 的 AirToss 版本"

    fun messageForHttpStatus(code: Int, host: String, port: Int): String = when (code) {
        400 -> "配对请求格式错误（HTTP 400）：请确认对方为${compatHint}后重试。"
        401 -> "对方拒绝访问（HTTP 401）：请重新配对。"
        403 -> "配对码不正确（HTTP 403）：请核对对方屏幕上显示的最新 6 位配对码后重试。"
        404 -> "对方返回错误（HTTP 404）：该地址可能不是 AirToss 中枢或端口错误，请确认端口为 $port 且对方为${compatHint}。"
        429 -> "配对失败次数过多（HTTP 429）：请 1 分钟后重试。"
        503 -> "对方返回错误（HTTP 503）：对方正忙，请稍后重试。"
        in 400..499 -> "对方返回错误（HTTP $code）：请确认对方为${compatHint}，并核对地址（$host:$port）。"
        in 500..599 -> "对方返回错误（HTTP $code）：对方中枢内部错误，请稍后重试或重启对方的 AirToss。"
        else -> "配对失败（HTTP $code）：请确认对方为${compatHint}，并核对地址（$host:$port）。"
    }

    fun messageForMissingToken(): String =
        "配对成功但对方未返回授权令牌：可能版本不兼容或地址指向了其他服务，请确认对方为${compatHint}。"

    fun messageForIncompleteReply(): String =
        "对方返回的数据不完整（缺少设备标识）：可能版本不兼容，请确认对方为${compatHint}。"

    private fun causeChain(error: Throwable): List<Throwable> {
        val chain = ArrayList<Throwable>(4)
        var current: Throwable? = error
        var guard = 0
        while (current != null && guard < 12) {
            chain.add(current)
            current = current.cause
            guard++
        }
        return chain
    }
}
