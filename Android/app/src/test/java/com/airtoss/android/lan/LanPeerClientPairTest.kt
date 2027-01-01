package com.airtoss.android.lan

import com.airtoss.android.model.LanPairedClient
import com.airtoss.android.model.LanSavedPeer
import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test
import java.net.InetAddress
import java.net.ServerSocket
import java.util.concurrent.atomic.AtomicInteger

class LanPeerClientPairTest {
    private class FakeDelegate(override val expectedPin: String) : LanControlDelegate {
        override val deviceId = "pixel-test-1"
        override val deviceName = "Pixel Test"
        private val clients = mutableListOf<LanPairedClient>()
        override fun pairedClients(): List<LanPairedClient> = clients.toList()
        override fun addPairedClient(client: LanPairedClient) {
            clients.removeAll { it.clientId == client.clientId }
            clients.add(client)
        }

        override fun stateJson(): JSONObject = JSONObject()
            .put("device_id", deviceId)
            .put("device_name", deviceName)
            .put("platform", "android")
            .put("active", false)
            .put("status", "未连接")
            .put("volume", 50)
            .put("latency_ms", 240)

        override fun connect(receiverId: String?, force: Boolean, clientId: String, sourceReceiverId: String?): String? = null
        override fun disconnect(): String? = null
        override fun releaseForHandoff(receiverId: String?): String? = null
        override fun setVolume(volume: Int): String? = null
        override fun toggleMute(): String? = null
        override fun setLatency(latencyMs: Int): String? = null
    }

    /** Minimal one-shot HTTP server returning a fixed status line/body. */
    private class RawHttpServer(private val statusLine: String, private val responseBody: String) : AutoCloseable {
        private val server = ServerSocket(0, 1, InetAddress.getByName("127.0.0.1"))
        val port: Int = server.localPort
        private val worker = Thread({
            try {
                server.soTimeout = 5000
                server.accept().use { client ->
                    client.soTimeout = 5000
                    val input = client.getInputStream()
                    val header = StringBuilder()
                    var tail = ""
                    while (header.length < 16384) {
                        val b = input.read()
                        if (b < 0) break
                        val ch = b.toChar()
                        header.append(ch)
                        tail = (tail + ch).takeLast(4)
                        if (tail == "\r\n\r\n") break
                    }
                    val contentLength = Regex("(?i)content-length:\\s*(\\d+)")
                        .find(header.toString())?.groupValues?.get(1)?.toIntOrNull() ?: 0
                    var remaining = contentLength
                    while (remaining > 0) {
                        val skipped = input.skip(remaining.toLong())
                        if (skipped > 0) {
                            remaining -= skipped.toInt()
                        } else if (input.read() < 0) {
                            break
                        } else {
                            remaining -= 1
                        }
                    }
                    val bodyBytes = responseBody.toByteArray(Charsets.UTF_8)
                    val head = "HTTP/1.1 $statusLine\r\n" +
                        "Content-Type: application/json; charset=utf-8\r\n" +
                        "Content-Length: ${bodyBytes.size}\r\n" +
                        "Connection: close\r\n\r\n"
                    client.getOutputStream().write(head.toByteArray(Charsets.US_ASCII))
                    client.getOutputStream().write(bodyBytes)
                    client.getOutputStream().flush()
                }
            } catch (_: Exception) {
            }
        }, "test-raw-http").apply {
            isDaemon = true
            start()
        }

        override fun close() {
            try { server.close() } catch (_: Exception) {}
            try { worker.join(1000) } catch (_: InterruptedException) {}
        }
    }

    private fun newClient(localPort: Int = 47892) = LanPeerClient(
        localDeviceId = { "phone-test-1" },
        localDeviceName = { "Pixel Test" },
        localServerPort = { localPort }
    )

    private fun failureMessage(block: suspend () -> LanSavedPeer): String = runBlocking {
        try {
            block()
            fail("Expected IllegalStateException")
            ""
        } catch (e: IllegalStateException) {
            e.message.orEmpty()
        }
    }

    @Test
    fun pairWithWrongPinReportsFriendly403WithoutLeakingPins() {
        val server = LanControlServer(FakeDelegate("246810"), rateLimiter = PinRateLimiter(maxFailures = 10))
        assertTrue(server.start(0))
        try {
            val msg = failureMessage { newClient().pair("127.0.0.1", server.port, "000000") }
            assertTrue(msg, msg.contains("配对码不正确"))
            assertTrue(msg, msg.contains("最新 6 位配对码"))
            assertTrue(msg, msg.contains("HTTP 403"))
            assertFalse(msg, msg.contains("000000"))
            assertFalse(msg, msg.contains("246810"))
            assertFalse(msg, msg.contains("Bearer"))
        } finally {
            server.stop()
        }
    }

    @Test
    fun pairWithEmptyPinReports400() {
        val server = LanControlServer(FakeDelegate("246810"))
        assertTrue(server.start(0))
        try {
            val msg = failureMessage { newClient().pair("127.0.0.1", server.port, "   ") }
            assertTrue(msg, msg.contains("请求格式错误"))
            assertTrue(msg, msg.contains("HTTP 400"))
        } finally {
            server.stop()
        }
    }

    @Test
    fun pairRateLimitReports429() {
        val server = LanControlServer(FakeDelegate("246810"), rateLimiter = PinRateLimiter(maxFailures = 1))
        assertTrue(server.start(0))
        try {
            val first = failureMessage { newClient().pair("127.0.0.1", server.port, "111111") }
            assertTrue(first, first.contains("配对码不正确"))
            val second = failureMessage { newClient().pair("127.0.0.1", server.port, "246810") }
            assertTrue(second, second.contains("配对失败次数过多"))
            assertTrue(second, second.contains("1 分钟后重试"))
            assertFalse(second, second.contains("246810"))
        } finally {
            server.stop()
        }
    }

    @Test
    fun pairSuccessSavesPeerAndRefreshesState() {
        val server = LanControlServer(FakeDelegate("246810"))
        assertTrue(server.start(0))
        try {
            val client = newClient()
            // Whitespace around host and PIN is tolerated (UI fields are free text).
            val saved = runBlocking { client.pair(" 127.0.0.1 ", server.port, " 246810 ") }
            assertEquals("pixel-test-1", saved.deviceId)
            assertEquals("Pixel Test", saved.name)
            assertEquals("android", saved.platform)
            assertEquals("127.0.0.1", saved.host)
            assertEquals(server.port, saved.port)
            assertTrue(saved.token.isNotBlank())
            assertFalse(saved.token.contains("246810"))

            val state = runBlocking { client.refreshPeer(saved, listOf(saved)) }
            assertTrue(state != null)
            assertEquals("pixel-test-1", state!!.optString("device_id"))
            val peer = client.peers.value.firstOrNull { it.deviceId == "pixel-test-1" }
            assertTrue("paired peer should be published", peer != null)
            assertTrue(peer!!.paired)
            assertTrue(peer.online)
        } finally {
            server.stop()
        }
    }

    @Test
    fun pairAgainstClosedPortReportsHubNotRunning() {
        val freePort = ServerSocket(0, 1, InetAddress.getByName("127.0.0.1")).use { it.localPort }
        val msg = failureMessage { newClient().pair("127.0.0.1", freePort, "246810") }
        assertTrue(msg, msg.contains("未开启 AirToss 中枢") || msg.contains("连接超时"))
        assertTrue(msg, msg.contains("$freePort"))
        assertFalse(msg, msg.contains("Connection refused"))
    }

    @Test
    fun pairWithInvalidAddressReportsAddressGuidance() {
        val publicMsg = failureMessage { newClient().pair("8.8.8.8", 47892, "246810") }
        assertTrue(publicMsg, publicMsg.contains("地址无效"))
        assertTrue(publicMsg, publicMsg.contains("IPv4"))
        val junkMsg = failureMessage { newClient().pair("not-an-ip", 47892, "246810") }
        assertTrue(junkMsg, junkMsg.contains("地址无效"))
    }

    @Test
    fun rawHttpResponsesMapToFriendlyMessages() {
        data class RawCase(val status: String, val body: String, val expected: List<String>, val forbidden: List<String> = emptyList())
        val cases = listOf(
            RawCase("200 OK", "{}", listOf("令牌", "版本", "协议")),
            RawCase("200 OK", "{\"token\":\"tok-1\"}", listOf("设备标识", "版本")),
            RawCase("200 OK", "not-json", listOf("令牌", "版本")),
            RawCase("401 Unauthorized", "{\"error\":\"未配对\"}", listOf("对方拒绝访问", "重新配对")),
            RawCase("400 Bad Request", "{\"error\":\"bad\"}", listOf("请求格式错误", "HTTP 400")),
            RawCase("403 Forbidden", "{\"error\":\"自定义错误内容\"}", listOf("配对码不正确", "最新 6 位配对码"), listOf("自定义错误内容")),
            RawCase("404 Not Found", "{}", listOf("HTTP 404", "协议 v1")),
            RawCase("429 Too Many Requests", "{}", listOf("配对失败次数过多", "1 分钟后重试")),
            RawCase("500 Internal Server Error", "{\"error\":\"boom\"}", listOf("对方返回错误（HTTP 500）"), listOf("boom")),
            RawCase("503 Service Unavailable", "{\"error\":\"busy\"}", listOf("HTTP 503", "正忙")),
            RawCase("418 I'm a teapot", "{}", listOf("对方返回错误（HTTP 418）"))
        )
        for (case in cases) {
            RawHttpServer(case.status, case.body).use { server ->
                val msg = failureMessage { newClient().pair("127.0.0.1", server.port, "246810") }
                for (expected in case.expected) assertTrue("$case -> $msg", msg.contains(expected))
                for (forbidden in case.forbidden) assertFalse("$case -> $msg", msg.contains(forbidden))
                assertFalse("$case -> $msg", msg.contains("Bearer"))
            }
        }
    }

    @Test
    fun rawSuccessResponseBuildsSavedPeer() {
        val calls = AtomicInteger(0)
        RawHttpServer(
            "200 OK",
            "{\"token\":\"tok-abc\",\"device_id\":\"win-1\",\"device_name\":\"PC\",\"platform\":\"windows\"}"
        ).use { server ->
            val saved = runBlocking { newClient().pair("127.0.0.1", server.port, "123456") }
            calls.incrementAndGet()
            assertEquals("win-1", saved.deviceId)
            assertEquals("PC", saved.name)
            assertEquals("windows", saved.platform)
            assertEquals("tok-abc", saved.token)
            assertEquals("127.0.0.1", saved.host)
            assertEquals(server.port, saved.port)
        }
        assertEquals(1, calls.get())
    }
}
