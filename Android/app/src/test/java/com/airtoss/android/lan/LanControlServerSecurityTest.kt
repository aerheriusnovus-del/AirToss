package com.airtoss.android.lan

import com.airtoss.android.model.LanPairedClient
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.OutputStream
import java.net.HttpURLConnection
import java.net.InetAddress
import java.net.Socket
import java.net.URL
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArrayList

class LanControlServerSecurityTest {
    private class RecordingDelegate(override val expectedPin: String = "123456") : LanControlDelegate {
        override val deviceId = "android-hub-1"
        override val deviceName = "Test Hub"
        val clients = CopyOnWriteArrayList<LanPairedClient>()
        val volumeCalls = CopyOnWriteArrayList<Int>()
        val latencyCalls = CopyOnWriteArrayList<Int>()
        val connectIds = CopyOnWriteArrayList<String?>()
        val releasedIds = CopyOnWriteArrayList<String?>()
        val muteCount = java.util.concurrent.atomic.AtomicInteger(0)
        val disconnectCount = java.util.concurrent.atomic.AtomicInteger(0)
        val denyRules = ConcurrentHashMap<String, String>()
        @Volatile var volumeFailure: RuntimeException? = null

        override fun pairedClients(): List<LanPairedClient> = clients.toList()
        override fun addPairedClient(client: LanPairedClient) {
            clients.removeAll { it.clientId.equals(client.clientId, ignoreCase = true) }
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

        override fun connect(receiverId: String?, force: Boolean, clientId: String, sourceReceiverId: String?): String? {
            connectIds.add(receiverId)
            return null
        }
        override fun disconnect(): String? {
            disconnectCount.incrementAndGet()
            return null
        }
        override fun releaseForHandoff(receiverId: String?): String? {
            releasedIds.add(receiverId)
            return null
        }
        override fun setVolume(volume: Int): String? {
            val fail = volumeFailure
            if (fail != null) throw fail
            volumeCalls.add(volume)
            return null
        }
        override fun toggleMute(): String? {
            muteCount.incrementAndGet()
            return null
        }
        override fun setLatency(latencyMs: Int): String? {
            latencyCalls.add(latencyMs)
            return null
        }
        override fun authorize(caller: LanPairedClient, action: String): String? = denyRules[action]
    }

    private fun http(method: String, url: String, token: String? = null, body: String? = null): Pair<Int, String> {
        val conn = (URL(url).openConnection() as HttpURLConnection).apply {
            requestMethod = method
            connectTimeout = 3000
            readTimeout = 8000
            if (token != null) setRequestProperty("Authorization", "Bearer $token")
            if (body != null) {
                doOutput = true
                setRequestProperty("Content-Type", "application/json; charset=utf-8")
                outputStream.use { it.write(body.toByteArray(Charsets.UTF_8)) }
            }
        }
        return try {
            val code = conn.responseCode
            val stream = if (code in 200..299) conn.inputStream else conn.errorStream
            code to (stream?.bufferedReader(Charsets.UTF_8)?.use { it.readText() }.orEmpty())
        } finally {
            conn.disconnect()
        }
    }

    private fun rawExchange(port: Int, payload: String): Pair<Int, String> {
        Socket(InetAddress.getByName("127.0.0.1"), port).use { sock ->
            sock.soTimeout = 6000
            val out = sock.getOutputStream()
            out.write(payload.toByteArray(Charsets.US_ASCII))
            out.flush()
            sock.shutdownOutput()
            val raw = sock.getInputStream().readBytes().toString(Charsets.UTF_8)
            val head = raw.substringBefore("\r\n")
            val status = head.split(" ").getOrNull(1)?.toIntOrNull() ?: -1
            return status to raw.substringAfter("\r\n\r\n", "")
        }
    }

    private fun rawPost(port: Int, path: String, token: String?, headerLines: String, body: String): Pair<Int, String> {
        val auth = if (token != null) "Authorization: Bearer $token\r\n" else ""
        val req = "POST $path HTTP/1.1\r\nHost: 127.0.0.1\r\n$auth$headerLines\r\n$body"
        return rawExchange(port, req)
    }

    private fun pairToken(port: Int): String {
        val (code, text) = http("POST", "http://127.0.0.1:$port/pair", body = """{"pin":"123456","client_id":"win-1"}""")
        assertEquals(200, code)
        return JSONObject(text).getString("token")
    }

    private fun withServer(
        fake: RecordingDelegate = RecordingDelegate(),
        limiter: PinRateLimiter = PinRateLimiter(),
        block: (RecordingDelegate, LanControlServer) -> Unit
    ) {
        val server = LanControlServer(fake, 0, limiter)
        assertTrue(server.start(0))
        try {
            block(fake, server)
        } finally {
            server.stop()
        }
    }

    @Test
    fun pingIsPublicAndPairReturnsProtocolAndUsableToken() {
        withServer { fake, server ->
            val base = "http://127.0.0.1:${server.port}"
            val (pingCode, pingText) = http("GET", "$base/ping")
            assertEquals(200, pingCode)
            val ping = JSONObject(pingText)
            assertEquals("AirToss", ping.getString("app"))
            assertFalse(ping.has("token"))
            assertFalse(ping.has("pin"))

            assertEquals(401, http("GET", "$base/v1/state").first)
            assertEquals(401, http("GET", "$base/v1/state", token = "wrong-token").first)

            val badPair = http("POST", "$base/pair", body = """{"pin":null,"client_id":"win-1"}""")
            assertEquals(400, badPair.first)
            assertFalse(JSONObject(badPair.second).toString().contains("null-pin"))

            val (code, body) = http("POST", "$base/pair", body = """{"pin":"123456","client_id":"win-1"}""")
            assertEquals(200, code)
            val obj = JSONObject(body)
            assertEquals(LanControlProtocol.PROTOCOL_VERSION, obj.getInt("protocol"))
            val token = obj.getString("token")
            assertTrue(LanControlProtocol.fixedEquals(LanControlProtocol.hashToken(token), fake.clients.first().tokenHashHex))

            assertEquals(200, http("GET", "$base/v1/state", token = token).first)
        }
    }

    @Test
    fun pairRateLimitLocksOutCaseNormalizedRemoteKey() {
        withServer(limiter = PinRateLimiter(maxFailures = 2, windowMs = 60_000, lockoutMs = 60_000)) { _, server ->
            val base = "http://127.0.0.1:${server.port}/pair"
            assertEquals(403, http("POST", base, body = """{"pin":"111111","client_id":"a"}""").first)
            assertEquals(403, http("POST", base, body = """{"pin":"222222","client_id":"a"}""").first)
            val (lockedCode, _) = http("POST", base, body = """{"pin":"123456","client_id":"a"}""")
            assertEquals(429, lockedCode)
        }
    }

    @Test
    fun authorizeHookDeniesEachActionWith403AndSkipsDelegate() {
        withServer { fake, server ->
            val token = pairToken(server.port)
            val base = "http://127.0.0.1:${server.port}"
            val requests = listOf(
                Triple("/v1/connect", """{"id":"hp-1"}""", "connect"),
                Triple("/v1/disconnect", "{}", "disconnect"),
                Triple("/v1/handoff-release", """{"receiver_id":"hp-1"}""", "handoff_release"),
                Triple("/v1/volume", """{"value":70}""", "volume"),
                Triple("/v1/mute", "{}", "mute"),
                Triple("/v1/latency", """{"value":300}""", "latency")
            )
            fake.denyRules[requests.first().third] = "test-deny" // replaced below per-action
            fake.denyRules.clear()

            for ((path, body, action) in requests) {
                fake.denyRules.clear()
                val reason = "禁止执行 $action 原因"
                fake.denyRules[action] = reason
                val (code, resp) = http("POST", "$base$path", token = token, body = body)
                assertEquals("action=$action", 403, code)
                assertEquals(reason, JSONObject(resp).getString("error"))
            }
            assertEquals(0, fake.connectIds.size)
            assertEquals(0, fake.disconnectCount.get())
            assertEquals(0, fake.releasedIds.size)
            assertEquals(0, fake.volumeCalls.size)
            assertEquals(0, fake.muteCount.get())
            assertEquals(0, fake.latencyCalls.size)
        }
    }

    @Test
    fun volumeAndLatencyRejectNonIntegersAndClampBounds() {
        withServer { fake, server ->
            val token = pairToken(server.port)
            val base = "http://127.0.0.1:${server.port}"
            val badVolumes = listOf(
                """{}""",
                """{"value":"80"}""",
                """{"value":null}""",
                """{"value":80.5}""",
                """{"value":80.0}""",
                """{"value":true}""",
                """{"value":null}""",
                "not-json",
                "[80]",
                ""
            )
            for (body in badVolumes) {
                assertEquals("body=$body", 400, http("POST", "$base/v1/volume", token, body).first)
            }
            assertEquals(0, fake.volumeCalls.size)

            assertEquals(200, http("POST", "$base/v1/volume", token, """{"value":250}""").first)
            assertEquals(200, http("POST", "$base/v1/volume", token, """{"value":-5}""").first)
            assertEquals(listOf(100, 0), fake.volumeCalls.toList())

            val badLatency = listOf("""{}""", """{"value":"200"}""", """{"value":1.5}""", """{"value":null}""", "")
            for (body in badLatency) {
                assertEquals("latency body=$body", 400, http("POST", "$base/v1/latency", token, body).first)
            }
            assertEquals(0, fake.latencyCalls.size)
            assertEquals(200, http("POST", "$base/v1/latency", token, """{"value":99999}""").first)
            assertEquals(200, http("POST", "$base/v1/latency", token, """{"value":-10}""").first)
            assertEquals(listOf(2000, 0), fake.latencyCalls.toList())
        }
    }

    @Test
    fun connectStrictValidationRejectsBadJsonAndFields() {
        withServer { fake, server ->
            val token = pairToken(server.port)
            val base = "http://127.0.0.1:${server.port}/v1/connect"
            val badBodies = listOf(
                "{broken",
                "[1,2]",
                "\"hello\"",
                "123",
                """{"id":null}""",
                """{"id":""}""",
                """{"id":"   "}""",
                """{"id":42}""",
                """{"force":"true"}""",
                """{"force":1}"""
            )
            for (body in badBodies) {
                assertEquals("body=$body", 400, http("POST", base, token, body).first)
            }
            assertEquals(0, fake.connectIds.size)

            assertEquals(200, http("POST", base, token, "{}").first)
            assertEquals(1, fake.connectIds.size)
            assertEquals(null, fake.connectIds[0])
            assertEquals(200, http("POST", base, token, """{"id":"hp-9","force":true}""").first)
            assertEquals("hp-9", fake.connectIds[1])
        }
    }


    @Test
    fun handoffReleaseRequiresNonBlankStringReceiverId() {
        withServer { fake, server ->
            val token = pairToken(server.port)
            val url = "http://127.0.0.1:${server.port}/v1/handoff-release"
            assertEquals(400, http("POST", url, token, null).first)
            val bad = listOf("{}", """{"receiver_id":""}""", """{"receiver_id":"   "}""", """{"receiver_id":null}""", "[]", "bad")
            for (body in bad) {
                assertEquals("body=$body", 400, http("POST", url, token, body).first)
            }
            assertEquals(0, fake.releasedIds.size)
            assertEquals(200, http("POST", url, token, """{"receiver_id":"hp-7"}""").first)
            assertEquals(listOf("hp-7"), fake.releasedIds.toList())
        }
    }

    @Test
    fun invalidOrDuplicateContentLengthReturns400AndOversizeReturns413() {
        withServer { fake, server ->
            val token = pairToken(server.port)
            val body = """{"value":80}"""
            val len = body.toByteArray(Charsets.UTF_8).size
            val badHeaders = listOf(
                "Content-Length: abc\r\n",
                "Content-Length: \r\n",
                "Content-Length: -1\r\n",
                "Content-Length: 99999999999999999999999999\r\n",
                "Content-Length: $len\r\nContent-Length: ${len + 1}\r\n",
                "Content-Length: $len\r\nContent-Length: $len\r\n"
            )
            for (headers in badHeaders) {
                val (code, _) = rawPost(server.port, "/v1/volume", token, headers, body)
                assertEquals("headers=$headers", 400, code)
            }
            assertEquals(0, fake.volumeCalls.size)

            val connectHeaders = "Content-Length: abc\r\n"
            val (cCode, _) = rawPost(server.port, "/v1/connect", token, connectHeaders, body)
            assertEquals(400, cCode)
            assertEquals(0, fake.connectIds.size)

            val (bigCode, _) = rawPost(server.port, "/v1/volume", token, "Content-Length: 9000\r\n", "")
            assertEquals(413, bigCode)
        }
    }

    @Test
    fun delegateRuntimeExceptionReturns500JsonWithoutLeakingSecrets() {
        withServer { fake, server ->
            val token = pairToken(server.port)
            fake.volumeFailure = RuntimeException("boom Bearer $token pin=123456")
            val (code, text) = http("POST", "http://127.0.0.1:${server.port}/v1/volume", token, """{"value":60}""")
            assertEquals(500, code)
            val json = JSONObject(text)
            assertTrue(json.has("error"))
            assertFalse(text.contains(token))
            assertFalse(text.contains("123456"))
            assertFalse(text.contains("boom"))
            assertFalse(text.contains("Bearer"))
        }
    }

    @Test
    fun stopClosesActiveSocketsReleasesPortAndRestartWorks() {
        val server = LanControlServer(RecordingDelegate(), 0)
        assertTrue(server.start(0))
        val boundPort = server.port
        val sock1 = Socket(InetAddress.getByName("127.0.0.1"), boundPort)
        val sock2 = Socket(InetAddress.getByName("127.0.0.1"), boundPort)
        try {
            sock1.soTimeout = 3000
            sock2.soTimeout = 3000
            sock1.getOutputStream().write("POST /v1/volume HTTP/1.1\r\nHost: x\r\nContent-Length: 20\r\n\r\n{\"val".toByteArray(Charsets.US_ASCII))
            sock1.getOutputStream().flush()
            Thread.sleep(200)

            server.stop()
            assertEquals(0, server.port)
            assertTrue(isClosedByPeer(sock1))
            assertTrue(isClosedByPeer(sock2))

            assertTrue(server.start(boundPort))
            assertEquals(boundPort, server.port)
            assertEquals(200, http("GET", "http://127.0.0.1:$boundPort/ping").first)
            server.stop()

            assertTrue(server.start(0))
            assertTrue(server.port > 0)
            assertEquals(200, http("GET", "http://127.0.0.1:${server.port}/ping").first)
        } finally {
            try { sock1.close() } catch (_: Exception) {}
            try { sock2.close() } catch (_: Exception) {}
            server.stop()
        }
    }

    private fun isClosedByPeer(sock: Socket): Boolean {
        return try {
            val v = sock.getInputStream().read()
            v < 0
        } catch (_: java.net.SocketException) {
            true
        } catch (_: java.io.IOException) {
            true
        }
    }

    @Test
    fun totalBudgetClosesSlowTrickleClient() {
        val server = LanControlServer(
            RecordingDelegate(),
            0,
            PinRateLimiter(),
            requestBudgetMs = 1500L,
            socketReadTimeoutMs = 10_000
        )
        assertTrue(server.start(0))
        var closed = false
        val start = System.currentTimeMillis()
        Socket(InetAddress.getByName("127.0.0.1"), server.port).use { sock ->
            sock.soTimeout = 3000
            val out: OutputStream = sock.getOutputStream()
            try {
                out.write("POST /pair HTTP/1.1\r\nHost: localhost\r\nContent-Length: 40\r\n\r\n".toByteArray(Charsets.US_ASCII))
                out.flush()
                while (System.currentTimeMillis() - start < 2_400L && !closed) {
                    try {
                        out.write('a'.code)
                        out.flush()
                    } catch (_: java.io.IOException) {
                        closed = true
                    }
                    Thread.sleep(200)
                }
                if (!closed) {
                    try {
                        closed = sock.getInputStream().read() < 0
                    } catch (_: java.net.SocketException) {
                        closed = true
                    } catch (_: java.io.IOException) {
                        closed = true
                    }
                }
            } finally {
                server.stop()
            }
        }
        val elapsed = System.currentTimeMillis() - start
        assertTrue("slow trickle client should be closed within total budget, closed=$closed elapsed=$elapsed", closed)
        assertTrue("elapsed=$elapsed", elapsed < 4_500L)
    }
}
