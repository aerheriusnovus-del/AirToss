package com.airtoss.android.lan

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.IOException
import java.net.ConnectException
import java.net.NoRouteToHostException
import java.net.SocketException
import java.net.SocketTimeoutException
import java.net.UnknownHostException

class LanPairDiagnosticsTest {
    private val host = "192.168.1.126"
    private val port = 47892

    private fun message(error: Throwable) = LanPairDiagnostics.messageForException(error, host, port)

    @Test
    fun timeoutMentionsSameWifiFirewallPortAndIp() {
        val direct = message(SocketTimeoutException("connect timed out"))
        assertEquals(PairFailureKind.TIMEOUT, LanPairDiagnostics.classify(SocketTimeoutException("read timed out")))
        assertTrue(direct.contains("连接超时"))
        assertTrue(direct.contains("同一 Wi-Fi"))
        assertTrue(direct.contains("Windows 防火墙"))
        assertTrue(direct.contains("TCP 47892"))
        assertTrue(direct.contains("$host:$port"))
        assertTrue(direct.contains("IP 地址"))
        assertTrue(direct.contains("Ensure-LanFirewall.ps1"))
    }

    @Test
    fun okHttpStyleConnectTimeoutIsClassifiedAsTimeout() {
        // Android's HttpURLConnection/OkHttp wraps a connect timeout in ConnectException with a
        // SocketTimeoutException cause, or reports "... after 3500ms".
        val wrapped = ConnectException("Failed to connect to /$host:$port").apply {
            initCause(SocketTimeoutException("failed to connect to /$host (port $port) from /192.168.1.157 (port 51234) after 3500ms"))
        }
        assertEquals(PairFailureKind.TIMEOUT, LanPairDiagnostics.classify(wrapped))
        assertTrue(message(wrapped).contains("连接超时"))

        val androidMessage = ConnectException("failed to connect to /$host (port $port) from /192.168.1.157 (port 51234) after 3500ms")
        assertEquals(PairFailureKind.TIMEOUT, LanPairDiagnostics.classify(androidMessage))
        assertTrue(message(androidMessage).contains("TCP 47892"))
    }

    @Test
    fun connectionRefusedPointsAtHubNotRunningOrPortClosed() {
        val plain = message(ConnectException("Connection refused: connect"))
        assertEquals(PairFailureKind.CONNECTION_REFUSED, LanPairDiagnostics.classify(ConnectException("Connection refused")))
        assertTrue(plain.contains("未开启 AirToss 中枢"))
        assertTrue(plain.contains("端口未监听"))
        assertTrue(plain.contains("$host:$port"))
        assertTrue(plain.contains("局域网中枢"))

        val wrapped = ConnectException("Failed to connect to /$host:$port").apply {
            initCause(ConnectException("failed to connect to /$host (port $port) after 0ms: isConnected failed: ECONNREFUSED (Connection refused)"))
        }
        assertEquals(PairFailureKind.CONNECTION_REFUSED, LanPairDiagnostics.classify(wrapped))
        assertTrue(message(wrapped).contains("未开启 AirToss 中枢"))
    }

    @Test
    fun noRouteAndUnknownHostGiveAddressGuidance() {
        val noRoute = message(NoRouteToHostException("No route to host"))
        assertEquals(PairFailureKind.UNREACHABLE, LanPairDiagnostics.classify(NoRouteToHostException("No route to host")))
        assertTrue(noRoute.contains("无法到达"))
        assertTrue(noRoute.contains("同一 Wi-Fi"))
        assertTrue(noRoute.contains("IP 地址"))

        val unreachable = message(SocketException("Network is unreachable"))
        assertEquals(PairFailureKind.UNREACHABLE, LanPairDiagnostics.classify(SocketException("Network is unreachable")))
        assertTrue(unreachable.contains("无法到达"))

        val unknown = message(UnknownHostException("airtoss.local"))
        assertEquals(PairFailureKind.ADDRESS, LanPairDiagnostics.classify(UnknownHostException("airtoss.local")))
        assertTrue(unknown.contains("地址无效"))
        assertTrue(unknown.contains("IPv4"))
        assertTrue(unknown.contains("47892"))

        val illegal = message(IllegalArgumentException("请输入可信局域网内的 IPv4 地址"))
        assertEquals(PairFailureKind.ADDRESS, LanPairDiagnostics.classify(IllegalArgumentException("bad host")))
        assertTrue(illegal.contains("地址无效"))
    }

    @Test
    fun genericIoFailuresAreFriendlyAndNeverLeakRawSecrets() {
        val reset = message(IOException("Connection reset"))
        assertEquals(PairFailureKind.NETWORK, LanPairDiagnostics.classify(IOException("Connection reset")))
        assertTrue(reset.contains("通信中断"))
        assertTrue(reset.contains("TCP 47892"))

        val timeoutCause = IOException("request failed").apply { initCause(SocketTimeoutException("read timed out")) }
        assertEquals(PairFailureKind.TIMEOUT, LanPairDiagnostics.classify(timeoutCause))

        val refusedCause = IOException("request failed").apply { initCause(ConnectException("Connection refused")) }
        assertEquals(PairFailureKind.CONNECTION_REFUSED, LanPairDiagnostics.classify(refusedCause))

        val unknown = message(RuntimeException("boom with token=secret"))
        assertEquals(PairFailureKind.UNKNOWN, LanPairDiagnostics.classify(RuntimeException("boom")))
        assertTrue(unknown.contains("无法连接对方"))
        assertFalse(unknown.contains("secret"))
        assertFalse(unknown.contains("Bearer"))
        assertFalse(reset.contains("Bearer"))
    }

    @Test
    fun httpStatusesMapToActionableChineseMessages() {
        val m400 = LanPairDiagnostics.messageForHttpStatus(400, host, port)
        assertTrue(m400.contains("请求格式错误"))
        assertTrue(m400.contains("HTTP 400"))

        val m401 = LanPairDiagnostics.messageForHttpStatus(401, host, port)
        assertTrue(m401.contains("对方拒绝访问"))
        assertTrue(m401.contains("重新配对"))

        val m403 = LanPairDiagnostics.messageForHttpStatus(403, host, port)
        assertTrue(m403.contains("配对码不正确"))
        assertTrue(m403.contains("最新 6 位配对码"))
        assertTrue(m403.contains("HTTP 403"))

        val m404 = LanPairDiagnostics.messageForHttpStatus(404, host, port)
        assertTrue(m404.contains("对方返回错误（HTTP 404）"))
        assertTrue(m404.contains("47892"))

        val m429 = LanPairDiagnostics.messageForHttpStatus(429, host, port)
        assertTrue(m429.contains("配对失败次数过多"))
        assertTrue(m429.contains("1 分钟"))

        val m503 = LanPairDiagnostics.messageForHttpStatus(503, host, port)
        assertTrue(m503.contains("对方返回错误（HTTP 503）"))
        assertTrue(m503.contains("正忙"))

        val m500 = LanPairDiagnostics.messageForHttpStatus(500, host, port)
        assertTrue(m500.contains("对方返回错误（HTTP 500）"))
        assertTrue(m500.contains("稍后重试"))

        val m418 = LanPairDiagnostics.messageForHttpStatus(418, host, port)
        assertTrue(m418.contains("对方返回错误（HTTP 418）"))
        assertTrue(m418.contains("$host:$port"))

        val mOther = LanPairDiagnostics.messageForHttpStatus(302, host, port)
        assertTrue(mOther.contains("HTTP 302"))
        for (m in listOf(m400, m401, m403, m404, m429, m503, m500, m418, mOther)) {
            assertFalse(m.contains("Bearer"))
            assertFalse(m.contains("token"))
        }
    }

    @Test
    fun protocolMismatchMessagesExplainMissingFields() {
        val missingToken = LanPairDiagnostics.messageForMissingToken()
        assertTrue(missingToken.contains("令牌"))
        assertTrue(missingToken.contains("版本"))
        assertTrue(missingToken.contains("协议 v${LanControlProtocol.PROTOCOL_VERSION}"))
        assertTrue(missingToken.contains("AirToss"))
        assertFalse(missingToken.contains("2.0.1"))

        val incomplete = LanPairDiagnostics.messageForIncompleteReply()
        assertTrue(incomplete.contains("设备标识"))
        assertTrue(incomplete.contains("版本"))
        assertFalse(incomplete.contains("2.0.1"))
    }
}
