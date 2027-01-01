package com.airtoss.android.lan

import com.airtoss.android.model.LanSavedPeer
import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test
import java.net.InetAddress
import java.net.ServerSocket
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.atomic.AtomicBoolean

class LanPeerClientStateTest {
    private class MiniHttpServer(
        private val handler: (method: String, path: String, body: String) -> Pair<Int, String>
    ) : AutoCloseable {
        private val ss = ServerSocket(0, 16, InetAddress.getByName("127.0.0.1"))
        val port: Int = ss.localPort
        val requests = CopyOnWriteArrayList<String>()
        private val running = AtomicBoolean(true)
        private val worker = Thread({
            while (running.get()) {
                try {
                    val client = ss.accept()
                    try {
                        client.soTimeout = 4000
                        val input = client.getInputStream()
                        val headerBuf = StringBuilder()
                        var tail = ""
                        while (headerBuf.length < 16384) {
                            val b = input.read()
                            if (b < 0) break
                            headerBuf.append(b.toChar())
                            tail = (tail + b.toChar()).takeLast(4)
                            if (tail == "\r\n\r\n") break
                        }
                        val headText = headerBuf.toString()
                        val firstLine = headText.lineSequence().firstOrNull().orEmpty()
                        val parts = firstLine.split(" ")
                        val method = parts.getOrNull(0).orEmpty()
                        val path = parts.getOrNull(1).orEmpty().substringBefore('?')
                        val contentLength = Regex("(?i)content-length:\\s*(\\d+)").find(headText)
                            ?.groupValues?.get(1)?.toIntOrNull() ?: 0
                        val bodyBytes = ByteArray(contentLength)
                        var readSoFar = 0
                        while (readSoFar < contentLength) {
                            val n = input.read(bodyBytes, readSoFar, contentLength - readSoFar)
                            if (n < 0) break
                            readSoFar += n
                        }
                        val body = String(bodyBytes, 0, readSoFar, Charsets.UTF_8)
                        requests.add("$method $path")
                        val (code, respBody) = handler(method, path, body)
                        val bytes = respBody.toByteArray(Charsets.UTF_8)
                        val statusText = if (code == 200) "OK" else if (code == 409) "Conflict" else "Error"
                        val out = ("HTTP/1.1 $code $statusText\r\nContent-Type: application/json; charset=utf-8\r\n" +
                            "Content-Length: ${bytes.size}\r\nConnection: close\r\n\r\n").toByteArray(Charsets.US_ASCII)
                        client.getOutputStream().write(out)
                        client.getOutputStream().write(bytes)
                        client.getOutputStream().flush()
                    } catch (_: Exception) {
                    } finally {
                        try { client.close() } catch (_: Exception) {}
                    }
                } catch (_: Exception) {
                    break
                }
            }
        }, "mini-http-test").apply { isDaemon = true; start() }

        override fun close() {
            running.set(false)
            try { ss.close() } catch (_: Exception) {}
            try { worker.join(500) } catch (_: InterruptedException) {}
        }
    }

    private fun seedDiscovered(client: LanPeerClient, entry: DiscoveredLanPeer) {
        val field = LanPeerClient::class.java.getDeclaredField("discovered")
        field.isAccessible = true
        @Suppress("UNCHECKED_CAST")
        val map = field.get(client) as MutableMap<String, DiscoveredLanPeer>
        map[entry.deviceId.lowercase()] = entry
    }

    @Test
    fun mismatchedDeviceIdIsRejectedAndMarkedOffline() {
        MiniHttpServer { _, _, _ ->
            200 to """{"device_id":"other-hub","active":true,"status":"正在播放","streaming":true}"""
        }.use { server ->
            val client = LanPeerClient({ "phone-1" }, { "Phone" }, { 47892 })
            val saved = LanSavedPeer("hub-a", "Hub A", "windows", "127.0.0.1", server.port, "tok-1")
            val result = runBlocking { client.refreshPeer(saved, listOf(saved)) }
            assertNull(result)
            val ui = client.peers.value.first { it.deviceId == "hub-a" }
            assertFalse(ui.online)
            assertFalse(ui.active)
            assertFalse(ui.status.contains("正在播放"))
            assertEquals(listOf("GET /v1/state"), server.requests.toList())
        }
    }


    @Test
    fun newDiscoveredEndpointIsUsedVerifiedAndPreferredForPost() {
        val oldServer = MiniHttpServer { _, _, _ -> 200 to """{"device_id":"hub-a"}""" }
        val newState = JSONObject()
            .put("device_id", "HUB-A")
            .put("device_name", "Hub A Live")
            .put("platform", "windows")
            .put("active", true)
            .put("streaming", false)
            .put("packets_sent", 77)
            .put("handoff_release_on_ready", true)
            .put("live_latency", true)
            .put("can_connect", true)
            .put("can_request_connect", true)
            .put("status", "正在连接")
            .toString()
        val newServer = MiniHttpServer { _, path, _ ->
            when (path) {
                "/v1/state" -> 200 to newState
                "/v1/volume" -> 409 to """{"error":"音箱正忙，请稍候"}"""
                else -> 200 to """{"ok":true}"""
            }
        }
        try {
            val verified = mutableListOf<Triple<String, String, Int>>()
            var now = 1_000_000L
            val client = LanPeerClient(
                localDeviceId = { "phone-1" },
                localDeviceName = { "Phone" },
                localServerPort = { 47892 },
                onVerifiedEndpoint = { id, host, port -> verified.add(Triple(id, host, port)) },
                clockMs = { now }
            )
            seedDiscovered(
                client,
                DiscoveredLanPeer("hub-a", "Hub A", "windows", "127.0.0.1", newServer.port, now)
            )
            val saved = LanSavedPeer("hub-a", "Hub A", "windows", "127.0.0.1", oldServer.port, "tok-1")
            val state = runBlocking { client.refreshPeer(saved, listOf(saved)) }
            assertNotNull(state)
            assertEquals(1, verified.size)
            assertEquals(Triple("hub-a", "127.0.0.1", newServer.port), verified[0])
            assertTrue(oldServer.requests.isEmpty())
            assertTrue(newServer.requests.contains("GET /v1/state"))

            val ui = client.peers.value.first { it.deviceId == "hub-a" }
            assertTrue(ui.online)
            assertTrue(ui.active)
            assertFalse(ui.streaming)
            assertEquals(77L, ui.packetsSent)
            assertTrue(ui.handoffReleaseOnReady)
            assertTrue(ui.liveLatency)
            assertTrue(ui.canConnect)
            assertTrue(ui.canRequestConnect)

            val err = try {
                runBlocking { client.post(saved, "/v1/volume", JSONObject().put("value", 50), listOf(saved)) }
                null
            } catch (e: IllegalStateException) {
                e.message
            }
            assertNotNull(err)
            assertTrue(err!!.contains("音箱正忙"))
            assertTrue(newServer.requests.contains("POST /v1/volume"))
            assertTrue(oldServer.requests.isEmpty())
        } finally {
            oldServer.close()
            newServer.close()
        }
    }

    @Test
    fun stateCacheTtlExpiresOnlineAndStreamingFallsBackToActive() {
        MiniHttpServer { _, _, _ ->
            200 to """{"device_id":"hub-a","active":true,"status":"正在播放"}"""
        }.use { server ->
            var now = 500_000L
            val client = LanPeerClient({ "phone-1" }, { "Phone" }, { 47892 }, clockMs = { now })
            val saved = LanSavedPeer("hub-a", "Hub A", "windows", "127.0.0.1", server.port, "tok-1")
            assertNotNull(runBlocking { client.refreshPeer(saved, listOf(saved)) })
            val fresh = client.peers.value.first { it.deviceId == "hub-a" }
            assertTrue(fresh.online)
            assertTrue(fresh.streaming)

            now += LanPeerClient.STATE_TTL_MS + 1_000L
            client.publish(listOf(saved))
            val stale = client.peers.value.first { it.deviceId == "hub-a" }
            assertFalse(stale.online)
            assertFalse(stale.active)
            assertFalse(stale.streaming)
            assertFalse(stale.status.contains("正在播放"))
            assertEquals(fresh.lastStateAtMs, stale.lastStateAtMs)
        }
    }

    @Test
    fun beaconOnlyFreshnessAllowsShortTermOnlineWithoutFakingPlayback() {
        var now = 800_000L
        val client = LanPeerClient({ "phone-1" }, { "Phone" }, { 47892 }, clockMs = { now })
        val saved = LanSavedPeer("hub-b", "Hub B", "windows", "127.0.0.1", 47892, "tok")
        seedDiscovered(client, DiscoveredLanPeer("hub-b", "Hub B", "windows", "127.0.0.1", 47892, now))
        client.publish(listOf(saved))
        val ui = client.peers.value.first { it.deviceId == "hub-b" }
        assertTrue(ui.online)
        assertFalse(ui.active)
        assertFalse(ui.status.contains("正在播放"))

        now += 130_000L
        client.publish(listOf(saved))
        assertFalse(client.peers.value.first { it.deviceId == "hub-b" }.online)
    }

    @Test
    fun nonLanHostsBadPortsAndDisallowedLoopbackAreBlocked() {
        val client = LanPeerClient({ "phone-1" }, { "Phone" }, { 47892 })
        val publicPeer = LanSavedPeer("hub-p", "Pub", "windows", "8.8.8.8", 47892, "tok")
        assertNull(runBlocking { client.refreshPeer(publicPeer, listOf(publicPeer)) })
        val ex = try {
            runBlocking { client.post(publicPeer, "/v1/mute", null, listOf(publicPeer)) }
            fail("expected IllegalStateException")
            ""
        } catch (e: IllegalStateException) {
            e.message.orEmpty()
        }
        assertTrue(ex.contains("局域网") || ex.contains("地址"))

        for (badPort in listOf(0, -1, 70000)) {
            try {
                runBlocking { client.pair("192.168.1.50", badPort, "123456") }
                fail("expected IllegalStateException for port $badPort")
            } catch (e: IllegalStateException) {
                assertTrue(e.message.orEmpty().contains("地址无效"))
            }
        }

        MiniHttpServer { _, _, _ -> 200 to """{"device_id":"hub-l"}""" }.use { server ->
            val noLoop = LanPeerClient({ "p" }, { "P" }, { 1 }, allowLoopback = false)
            val loopPeer = LanSavedPeer("hub-l", "L", "windows", "127.0.0.1", server.port, "tok")
            assertNull(runBlocking { noLoop.refreshPeer(loopPeer, listOf(loopPeer)) })
            assertTrue(server.requests.isEmpty())
        }
    }
}
