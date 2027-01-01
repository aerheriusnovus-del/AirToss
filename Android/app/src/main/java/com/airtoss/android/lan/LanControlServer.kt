package com.airtoss.android.lan

import com.airtoss.android.model.LanPairedClient
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.OutputStream
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketException
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.ThreadFactory
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

interface LanControlDelegate {
    val deviceId: String
    val deviceName: String
    val expectedPin: String
    fun pairedClients(): List<LanPairedClient>
    fun addPairedClient(client: LanPairedClient)
    fun stateJson(): JSONObject
    fun connect(receiverId: String?, force: Boolean, clientId: String, sourceReceiverId: String?): String?
    fun disconnect(): String?
    fun releaseForHandoff(receiverId: String?): String?
    fun setVolume(volume: Int): String?
    fun toggleMute(): String?
    fun setLatency(latencyMs: Int): String?
    fun authorize(caller: LanPairedClient, action: String): String? = null
}

class LanControlServer(
    private val delegate: LanControlDelegate,
    requestedPort: Int = LanControlProtocol.CONTROL_PORT,
    private val rateLimiter: PinRateLimiter = PinRateLimiter(),
    private val requestBudgetMs: Long = 15_000L,
    private val socketReadTimeoutMs: Int = 10_000
) {
    private val defaultPort = requestedPort
    private val lifecycleLock = Any()
    private val running = AtomicBoolean(false)
    private val generation = AtomicLong(0L)
    private val activeSockets = ConcurrentHashMap.newKeySet<Socket>()

    @Volatile private var serverSocket: ServerSocket? = null
    @Volatile private var acceptThread: Thread? = null
    @Volatile private var pool: ThreadPoolExecutor? = null
    @Volatile private var deadlineScheduler: ScheduledExecutorService? = null

    @Volatile var port: Int = 0
        private set

    private class HttpReply(val status: String, val body: JSONObject)

    fun start(requestedPort: Int = defaultPort): Boolean = synchronized(lifecycleLock) {
        if (running.get()) return true
        val gen = generation.incrementAndGet()
        val ss = try {
            ServerSocket(requestedPort, 16, InetAddress.getByName("0.0.0.0"))
        } catch (_: Exception) {
            return false
        }
        val workerFactory = ThreadFactory { r -> Thread(r, "airtoss-lan-worker").apply { isDaemon = true } }
        val newPool = ThreadPoolExecutor(2, 8, 20L, TimeUnit.SECONDS, ArrayBlockingQueue(16), workerFactory)
        newPool.allowCoreThreadTimeOut(true)
        val newScheduler = Executors.newSingleThreadScheduledExecutor { r ->
            Thread(r, "airtoss-lan-deadline").apply { isDaemon = true }
        }

        pool = newPool
        deadlineScheduler = newScheduler
        serverSocket = ss
        port = ss.localPort
        running.set(true)

        val listener = Thread({
            while (running.get() && generation.get() == gen) {
                try {
                    val client = ss.accept()
                    val ip = client.inetAddress?.hostAddress.orEmpty()
                    if (!running.get() || generation.get() != gen) {
                        closeQuietly(client)
                        break
                    }
                    if (!LanControlProtocol.isPrivateV4(ip)) {
                        closeQuietly(client)
                        continue
                    }
                    activeSockets.add(client)
                    try {
                        newPool.execute { handleClient(client, gen, newScheduler) }
                    } catch (_: RejectedExecutionException) {
                        activeSockets.remove(client)
                        closeQuietly(client)
                    }
                } catch (_: SocketException) {
                    if (!running.get() || generation.get() != gen) break
                } catch (_: Exception) {
                    if (!running.get() || generation.get() - gen != 0L) break
                }
            }
        }, "airtoss-lan-server").apply { isDaemon = true }
        acceptThread = listener
        try {
            listener.start()
            return true
        } catch (_: Exception) {
            running.set(false)
            closeQuietly(ss)
            newPool.shutdownNow()
            newScheduler.shutdownNow()
            serverSocket = null
            pool = null
            deadlineScheduler = null
            port = 0
            return false
        }
    }

    fun stop() {
        val listenerToJoin: Thread?
        synchronized(lifecycleLock) {
            running.set(false)
            generation.incrementAndGet()
            closeQuietly(serverSocket)
            serverSocket = null
            port = 0
            try { pool?.shutdownNow() } catch (_: Exception) {}
            pool = null
            try { deadlineScheduler?.shutdownNow() } catch (_: Exception) {}
            deadlineScheduler = null
            for (s in activeSockets.toList()) closeQuietly(s)
            activeSockets.clear()
            listenerToJoin = acceptThread
            acceptThread = null
        }
        try { listenerToJoin?.join(1000) } catch (_: InterruptedException) { Thread.currentThread().interrupt() }
    }

    private fun handleClient(socket: Socket, gen: Long, sched: ScheduledExecutorService) {
        var timeoutFuture: ScheduledFuture<*>? = null
        var wroteReply = false
        try {
            if (!running.get() || generation.get() != gen) return
            timeoutFuture = try {
                sched.schedule({ closeQuietly(socket) }, requestBudgetMs.coerceAtLeast(100L), TimeUnit.MILLISECONDS)
            } catch (_: Exception) {
                null
            }
            val s = socket
            if (!running.get() || generation.get() != gen) return
            s.soTimeout = socketReadTimeoutMs
            val input = BufferedInputStream(s.getInputStream())
            val output = s.getOutputStream()
            val req = readRequest(input)
            val reply = when {
                req == null -> return
                req.errorStatus != null -> HttpReply(req.errorStatus, JSONObject().put("error", req.errorMessage ?: "bad_request"))
                else -> routeRequest(req, s.inetAddress?.hostAddress.orEmpty())
            }
            if (!running.get() || generation.get() != gen) return
            wroteReply = true
            writeJson(output, reply.status, reply.body)
        } catch (_: Exception) {
            if (!wroteReply) {
                try {
                    if (socket.isConnected && !socket.isClosed) {
                        writeJson(
                            socket.getOutputStream(),
                            "500 Internal Server Error",
                            JSONObject().put("error", "服务器内部错误，请稍后重试。")
                        )
                    }
                } catch (_: Exception) {
                }
            }
        } finally {
            try { timeoutFuture?.cancel(false) } catch (_: Exception) {}
            activeSockets.remove(socket)
            closeQuietly(socket)
        }
    }

    private data class ParsedRequest(
        val method: String,
        val path: String,
        val headers: Map<String, String>,
        val body: String,
        val errorStatus: String? = null,
        val errorMessage: String? = null
    )

    private fun badReq(msg: String) = ParsedRequest("", "", emptyMap(), "", "400 Bad Request", msg)
    private fun payloadTooLarge() = ParsedRequest("", "", emptyMap(), "", "413 Payload Too Large", "body_too_large")

    private fun readRequest(input: BufferedInputStream): ParsedRequest? {
        val maxHeader = 8192
        val maxBody = 8192
        val buf = ByteArray(maxHeader)
        var total = 0
        var headerEnd = -1
        while (total < maxHeader) {
            val n = input.read(buf, total, maxHeader - total)
            if (n <= 0) return if (total == 0) null else badReq("truncated_headers")
            total += n
            for (i in 0..total - 4) {
                if (buf[i] == '\r'.code.toByte() && buf[i + 1] == '\n'.code.toByte() &&
                    buf[i + 2] == '\r'.code.toByte() && buf[i + 3] == '\n'.code.toByte()
                ) {
                    headerEnd = i
                    break
                }
            }
            if (headerEnd >= 0) break
        }
        if (headerEnd < 0) return ParsedRequest("", "", emptyMap(), "", "431 Request Header Fields Too Large", "headers_too_large")

        val lines = String(buf, 0, headerEnd, Charsets.US_ASCII).split("\r\n")
        if (lines.size > 65) return ParsedRequest("", "", emptyMap(), "", "431 Request Header Fields Too Large", "too_many_headers")
        val parts = lines[0].split(" ").filter { it.isNotEmpty() }
        if (parts.size != 3) return badReq("invalid_request_line")

        val headers = mutableMapOf<String, String>()
        val contentLengths = mutableListOf<String>()
        for (i in 1 until lines.size) {
            val line = lines[i]
            if (line.isEmpty()) continue
            val colon = line.indexOf(':')
            if (colon <= 0) return badReq("invalid_header")
            val key = line.substring(0, colon).trim().lowercase()
            val value = line.substring(colon + 1).trim()
            if (key == "content-length") contentLengths.add(value)
            headers[key] = value
        }
        if (contentLengths.size > 1) return badReq("duplicate_content_length")

        val contentLength: Int
        if (contentLengths.isEmpty()) {
            contentLength = 0
        } else {
            val raw = contentLengths[0]
            if (!Regex("[0-9]+").matches(raw)) return badReq("invalid_content_length")
            val parsed = raw.toLongOrNull() ?: return badReq("invalid_content_length")
            if (parsed > maxBody.toLong()) return payloadTooLarge()
            contentLength = parsed.toInt()
        }

        val bodyStart = headerEnd + 4
        val already = total - bodyStart
        val bodyBytes = ByteArray(contentLength)
        if (contentLength > 0) {
            val copy = minOf(already, contentLength)
            if (copy > 0) System.arraycopy(buf, bodyStart, bodyBytes, 0, copy)
            var offset = copy
            while (offset < contentLength) {
                val n = input.read(bodyBytes, offset, contentLength - offset)
                if (n <= 0) return badReq("truncated_body")
                offset += n
            }
        }
        val path = parts[1].substringBefore('?')
        val bodyText = if (contentLength > 0) String(bodyBytes, Charsets.UTF_8) else ""
        return ParsedRequest(parts[0].uppercase(), path, headers, bodyText)
    }

    private fun parseJsonObject(raw: String): JSONObject? {
        val t = raw.trim()
        if (!t.startsWith("{") || !t.endsWith("}")) return null
        return try {
            JSONObject(t)
        } catch (_: Exception) {
            null
        }
    }

    private fun strictInt(obj: JSONObject, key: String): Long? {
        if (!obj.has(key)) return null
        val v = obj.opt(key) ?: return null
        return when (v) {
            is Int -> v.toLong()
            is Long -> v
            is Short -> v.toLong()
            is Byte -> v.toLong()
            else -> null
        }
    }

    private fun nullableString(obj: JSONObject, key: String): String? =
        (obj.opt(key) as? String)?.trim()?.ifBlank { null }

    private fun closeQuietly(closeable: java.io.Closeable?) {
        if (closeable == null) return
        try { closeable.close() } catch (_: Exception) {}
    }

    private fun writeJson(out: OutputStream, status: String, body: JSONObject) {
        val bytes = body.toString().toByteArray(Charsets.UTF_8)
        val header = ("HTTP/1.1 $status\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            "Content-Length: ${bytes.size}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n").toByteArray(Charsets.US_ASCII)
        out.write(header)
        out.write(bytes)
        out.flush()
    }

    private fun httpError(status: String, message: String) = HttpReply(status, JSONObject().put("error", message))

    private fun checkAction(caller: LanPairedClient, action: String): HttpReply? {
        val reason = delegate.authorize(caller, action) ?: return null
        return httpError("403 Forbidden", reason)
    }

    private fun routeRequest(req: ParsedRequest, remoteIp: String): HttpReply {
        if (req.method == "GET" && req.path == "/ping") {
            return HttpReply(
                "200 OK",
                JSONObject()
                    .put("app", "AirToss")
                    .put("device_id", delegate.deviceId)
                    .put("device_name", delegate.deviceName)
                    .put("platform", "android")
                    .put("protocol", LanControlProtocol.PROTOCOL_VERSION)
                    .put("requires_pair", true)
            )
        }
        if (req.method == "POST" && req.path == "/pair") {
            if (rateLimiter.isLockedOut(remoteIp)) {
                return httpError("429 Too Many Requests", "配对失败次数过多，请 1 分钟后重试。")
            }
            val body = parseJsonObject(req.body)
                ?: return httpError("400 Bad Request", "配对请求不是有效的 JSON 对象。")
            val pinValue = body.opt("pin")
            val clientIdValue = body.opt("client_id")
            if (pinValue !is String || pinValue.isBlank() || clientIdValue !is String || clientIdValue.isBlank()) {
                return httpError("400 Bad Request", "缺少配对码或客户端标识。")
            }
            val pin = pinValue.trim()
            val clientId = clientIdValue.trim()
            if (!LanControlProtocol.fixedEquals(pin, delegate.expectedPin.trim())) {
                rateLimiter.recordFailure(remoteIp)
                return httpError("403 Forbidden", "配对码不正确。")
            }
            rateLimiter.recordSuccess(remoteIp)
            val token = LanControlProtocol.generateToken()
            val clientName = (body.opt("client_name") as? String)?.trim().orEmpty().ifBlank { "AirToss 设备" }
            val clientPlatform = (body.opt("platform") as? String)?.trim().orEmpty().ifBlank { "unknown" }
            delegate.addPairedClient(
                LanPairedClient(
                    clientId = clientId,
                    name = clientName,
                    platform = clientPlatform,
                    tokenHashHex = LanControlProtocol.hashToken(token)
                )
            )
            return HttpReply(
                "200 OK",
                JSONObject()
                    .put("token", token)
                    .put("device_id", delegate.deviceId)
                    .put("device_name", delegate.deviceName)
                    .put("platform", "android")
                    .put("protocol", LanControlProtocol.PROTOCOL_VERSION)
            )
        }
        if (!req.path.startsWith("/v1/")) {
            return httpError("404 Not Found", "not_found")
        }

        val auth = req.headers["authorization"].orEmpty()
        val bearer = if (auth.startsWith("Bearer ", ignoreCase = true)) auth.substring(7).trim() else ""
        val hash = if (bearer.isNotEmpty()) LanControlProtocol.hashToken(bearer) else ""
        val caller = if (hash.isNotEmpty()) {
            findCaller(hash)
        } else null
        if (caller == null) {
            return httpError("401 Unauthorized", "未配对或凭据已失效。")
        }

        if (req.method == "GET" && req.path == "/v1/state") {
            return HttpReply("200 OK", delegate.stateJson())
        }
        if (req.method != "POST") {
            return httpError("405 Method Not Allowed", "method_not_allowed")
        }
        when (req.path) {
            "/v1/connect" -> {
                val b = if (req.body.isBlank()) JSONObject() else parseJsonObject(req.body)
                    ?: return httpError("400 Bad Request", "connect 请求体不是有效的 JSON 对象。")
                val rawId = b.opt("id")
                if (b.has("id") && (rawId !is String || rawId.isBlank())) {
                    return httpError("400 Bad Request", "id 必须是非空字符串。")
                }
                val rawForce = b.opt("force")
                if (b.has("force") && rawForce !is Boolean) {
                    return httpError("400 Bad Request", "force 必须是布尔值。")
                }
                checkAction(caller, "connect")?.let { return it }
                val force = (rawForce as? Boolean) ?: false
                val sourceId = nullableString(b, "source_receiver_id")
                val err = delegate.connect((rawId as String?)?.trim(), force, caller.clientId, sourceId)
                if (err != null) return httpError("409 Conflict", err)
                return HttpReply("200 OK", JSONObject().put("ok", true).put("state", delegate.stateJson()))
            }
            "/v1/disconnect" -> {
                checkAction(caller, "disconnect")?.let { return it }
                val err = delegate.disconnect()
                if (err != null) return httpError("409 Conflict", err)
                return HttpReply("200 OK", JSONObject().put("ok", true).put("state", delegate.stateJson()))
            }
            "/v1/handoff-release" -> {
                val b = parseJsonObject(req.body)
                    ?: return httpError("400 Bad Request", "请求体必须是 JSON 对象。")
                val rid = b.opt("receiver_id")
                if (rid !is String || rid.isBlank()) {
                    return httpError("400 Bad Request", "receiver_id 必须是非空字符串。")
                }
                checkAction(caller, "handoff_release")?.let { return it }
                val err = delegate.releaseForHandoff(rid.trim())
                if (err != null) return httpError("409 Conflict", err)
                return HttpReply("200 OK", JSONObject().put("released", true).put("state", delegate.stateJson()))
            }
            else -> return routeRemainingV1(req, caller)
        }
    }

    private fun findCaller(hash: String): LanPairedClient? =
        delegate.pairedClients().firstOrNull { client ->
            LanControlProtocol.fixedEquals(hash, client.tokenHashHex.lowercase())
        }

    private fun routeRemainingV1(req: ParsedRequest, caller: LanPairedClient): HttpReply {
        return when (req.path) {
            "/v1/volume" -> {
                val b = parseJsonObject(req.body)
                    ?: return httpError("400 Bad Request", "invalid_volume")
                val value = strictInt(b, "value")
                    ?: return httpError("400 Bad Request", "invalid_volume")
                checkAction(caller, "volume")?.let { return it }
                val err = delegate.setVolume(value.coerceIn(0L, 100L).toInt())
                if (err != null) httpError("409 Conflict", err)
                else HttpReply("200 OK", JSONObject().put("ok", true))
            }
            "/v1/mute" -> {
                checkAction(caller, "mute")?.let { return it }
                val err = delegate.toggleMute()
                if (err != null) httpError("409 Conflict", err)
                else HttpReply("200 OK", JSONObject().put("ok", true))
            }
            "/v1/latency" -> {
                val b = parseJsonObject(req.body)
                    ?: return httpError("400 Bad Request", "invalid_latency")
                val value = strictInt(b, "value")
                    ?: return httpError("400 Bad Request", "invalid_latency")
                checkAction(caller, "latency")?.let { return it }
                val err = delegate.setLatency(value.coerceIn(0L, 2000L).toInt())
                if (err != null) httpError("409 Conflict", err)
                else HttpReply("200 OK", JSONObject().put("ok", true))
            }
            else -> httpError("405 Method Not Allowed", "method_not_allowed")
        }
    }
}
