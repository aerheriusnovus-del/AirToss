package com.airtoss.android.lan

import com.airtoss.android.model.LanPairedClient
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.HttpURLConnection
import java.net.URL

class LanControlProtocolTest {
    private class FakeDelegate(override val expectedPin: String) : LanControlDelegate {
        override val deviceId = "pixel-test-1"
        override val deviceName = "Pixel Test"
        val clients = mutableListOf<LanPairedClient>()
        var active = false
        var volume = 50
        var latency = 240
        var released = false
        var handoffSource: Pair<String, String?>? = null

        override fun pairedClients(): List<LanPairedClient> = clients.toList()
        override fun addPairedClient(client: LanPairedClient) {
            clients.removeAll { it.clientId == client.clientId }
            clients.add(client)
        }

        override fun stateJson(): JSONObject = JSONObject()
            .put("device_id", deviceId)
            .put("device_name", deviceName)
            .put("platform", "android")
            .put("active", active)
            .put("status", if (active) "正在播放" else "未连接")
            .put("volume", volume)
            .put("latency_ms", latency)

        override fun connect(receiverId: String?, force: Boolean, clientId: String, sourceReceiverId: String?): String? {
            if (sourceReceiverId == null) active = true
            else handoffSource = clientId to sourceReceiverId
            return null
        }

        override fun disconnect(): String? {
            active = false
            return null
        }

        override fun releaseForHandoff(receiverId: String?): String? {
            released = true
            active = false
            return null
        }

        override fun setVolume(volume: Int): String? {
            this.volume = volume
            return null
        }

        override fun toggleMute(): String? = null
        override fun setLatency(latencyMs: Int): String? {
            latency = latencyMs
            return null
        }
    }

    private fun req(method: String, url: String, token: String? = null, body: String? = null): Pair<Int, String> {
        val conn = (URL(url).openConnection() as HttpURLConnection).apply {
            requestMethod = method
            connectTimeout = 3000
            readTimeout = 3000
            if (token != null) setRequestProperty("Authorization", "Bearer $token")
            if (body != null) {
                doOutput = true
                setRequestProperty("Content-Type", "application/json")
                outputStream.use { it.write(body.toByteArray(Charsets.UTF_8)) }
            }
        }
        return try {
            val code = conn.responseCode
            val s = if (code in 200..299) conn.inputStream else conn.errorStream
            code to (s?.bufferedReader()?.readText().orEmpty())
        } finally {
            conn.disconnect()
        }
    }

    @Test
    fun pairAuthAndHandoffFlowWorks() {
        val fake = FakeDelegate("123456")
        val server = LanControlServer(fake, rateLimiter = PinRateLimiter(maxFailures = 2))
        assertTrue(server.start(0))
        try {
            val base = "http://127.0.0.1:${server.port}"
            val (pingCode, pingBody) = req("GET", "$base/ping")
            assertEquals(200, pingCode)
            assertEquals("android", JSONObject(pingBody).getString("platform"))

            assertEquals(401, req("GET", "$base/v1/state").first)
            assertEquals(403, req("POST", "$base/pair", body = """{"pin":"000000","client_id":"win-1","client_name":"PC","platform":"windows"}""").first)

            val (pairCode, pairBody) = req("POST", "$base/pair", body = """{"pin":"123456","client_id":"win-1","client_name":"PC","platform":"windows"}""")
            assertEquals(200, pairCode)
            val token = JSONObject(pairBody).getString("token")

            assertEquals(200, req("POST", "$base/v1/connect", token,
                """{"id":"hp-1","force":true,"source_receiver_id":"pc-homepod"}""").first)
            assertEquals("win-1" to "pc-homepod", fake.handoffSource)
            assertFalse(fake.active)

            assertEquals(200, req("POST", "$base/v1/connect", token, """{"id":"hp-1","force":true}""").first)
            assertEquals(200, req("POST", "$base/v1/volume", token, """{"value":80}""").first)
            assertEquals(200, req("POST", "$base/v1/latency", token, """{"value":180}""").first)

            val (stCode, stBody) = req("GET", "$base/v1/state", token)
            assertEquals(200, stCode)
            val st = JSONObject(stBody)
            assertTrue(st.getBoolean("active"))
            assertEquals(80, st.getInt("volume"))
            assertEquals(180, st.getInt("latency_ms"))

            assertEquals(200, req("POST", "$base/v1/handoff-release", token, """{"receiver_id":"hp-1"}""").first)
            assertTrue(fake.released)
            assertFalse(fake.active)
        } finally {
            server.stop()
        }
    }

    @Test
    fun rateLimiterLocksAfterRepeatedFailures() {
        val fake = FakeDelegate("654321")
        val server = LanControlServer(fake, rateLimiter = PinRateLimiter(maxFailures = 2))
        assertTrue(server.start(0))
        try {
            val base = "http://127.0.0.1:${server.port}"
            assertEquals(403, req("POST", "$base/pair", body = """{"pin":"111111","client_id":"bad"}""").first)
            assertEquals(403, req("POST", "$base/pair", body = """{"pin":"222222","client_id":"bad"}""").first)
            assertEquals(429, req("POST", "$base/pair", body = """{"pin":"654321","client_id":"bad"}""").first)
        } finally {
            server.stop()
        }
    }
}
