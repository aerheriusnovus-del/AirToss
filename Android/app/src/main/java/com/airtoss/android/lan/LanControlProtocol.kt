package com.airtoss.android.lan

import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Base64
import java.util.Locale

object LanControlProtocol {
    fun isPrivateV4(host: String): Boolean {
        val fields = host.split('.')
        if (fields.size != 4 || fields.any { it.isEmpty() || it.length > 3 || it.any { c -> c !in '0'..'9' } ||
            (it.length > 1 && it.startsWith('0')) || (it.toIntOrNull() ?: -1) !in 0..255 }) return false
        val a = fields[0].toInt()
        val b = fields[1].toInt()
        return a == 10 || a == 127 || a == 172 && b in 16..31 || a == 192 && b == 168 || a == 169 && b == 254
    }

    const val PROTOCOL_VERSION = 1
    const val CONTROL_PORT = 47892
    const val BEACON_PORT = 47893
    const val MULTICAST_ADDRESS = "239.255.47.89"

    private val rng = SecureRandom()

    fun generatePin(): String = String.format("%06d", rng.nextInt(1_000_000))

    fun generateToken(): String {
        val bytes = ByteArray(32)
        rng.nextBytes(bytes)
        return Base64.getUrlEncoder().withoutPadding().encodeToString(bytes)
    }

    fun hashToken(token: String): String {
        val digest = MessageDigest.getInstance("SHA-256").digest(token.toByteArray(Charsets.UTF_8))
        return digest.joinToString("") { "%02x".format(it) }
    }

    fun fixedEquals(left: String, right: String): Boolean =
        MessageDigest.isEqual(left.toByteArray(Charsets.UTF_8), right.toByteArray(Charsets.UTF_8))
}

class PinRateLimiter(
    private val maxFailures: Int = 5,
    private val windowMs: Long = 60_000L,
    private val lockoutMs: Long = 60_000L,
    private val clock: () -> Long = { System.currentTimeMillis() }
) {
    private data class Entry(
        var failures: Int,
        var windowStart: Long,
        var lockedUntil: Long = 0L,
        var lastFailureAtMs: Long = 0L
    )

    private val map = HashMap<String, Entry>()
    private val cleanupIntervalMs: Long = maxOf(1_000L, minOf(windowMs, lockoutMs))
    private var lastCleanupMs: Long = clock()

    fun isLockedOut(key: String): Boolean {
        val now = clock()
        synchronized(map) {
            maybeCleanupLocked(now)
            val entry = map[key.lowercase(Locale.ROOT)] ?: return false
            if (entry.lockedUntil > now) return true
            if (entry.lockedUntil != 0L && now >= entry.lockedUntil) {
                entry.lockedUntil = 0L
                entry.failures = 0
                entry.windowStart = now
            }
            return false
        }
    }

    fun recordFailure(key: String) {
        val now = clock()
        synchronized(map) {
            maybeCleanupLocked(now)
            val k = key.lowercase(Locale.ROOT)
            val entry = map.getOrPut(k) { Entry(0, now, 0L, now) }
            if (entry.lockedUntil > now) return
            if (entry.lockedUntil != 0L || now - entry.windowStart >= windowMs) {
                entry.lockedUntil = 0L
                entry.windowStart = now
                entry.failures = 0
            }
            entry.failures++
            entry.lastFailureAtMs = now
            if (entry.failures >= maxFailures) {
                entry.lockedUntil = now + lockoutMs
                entry.failures = 0
                entry.windowStart = now
            }
        }
    }

    fun recordSuccess(key: String) {
        synchronized(map) {
            map.remove(key.lowercase(Locale.ROOT))
        }
    }

    internal fun trackedKeyCount(): Int = synchronized(map) { map.size }

    internal fun cleanupExpired(): Int {
        val now = clock()
        synchronized(map) {
            val before = map.size
            cleanupStaleLocked(now)
            lastCleanupMs = now
            return before - map.size
        }
    }

    private fun maybeCleanupLocked(now: Long) {
        if (now < lastCleanupMs || now - lastCleanupMs >= cleanupIntervalMs) {
            cleanupStaleLocked(now)
            lastCleanupMs = now
        }
    }

    private fun cleanupStaleLocked(now: Long) {
        val iterator = map.entries.iterator()
        while (iterator.hasNext()) {
            val entry = iterator.next().value
            if (entry.lockedUntil <= now && now - entry.lastFailureAtMs >= windowMs) {
                iterator.remove()
            }
        }
    }
}
