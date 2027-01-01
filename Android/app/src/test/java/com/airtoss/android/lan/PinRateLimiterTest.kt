package com.airtoss.android.lan

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class PinRateLimiterTest {
    @Test
    fun keyLookupIsCaseInsensitiveForLockoutFailureAndSuccess() {
        var now = 10_000L
        val limiter = PinRateLimiter(maxFailures = 3, windowMs = 60_000L, lockoutMs = 30_000L, clock = { now })
        limiter.recordFailure("Device-ABC")
        limiter.recordFailure("device-abc")
        assertFalse(limiter.isLockedOut("DEVICE-ABC"))
        limiter.recordFailure("dEvIcE-aBc")
        assertTrue(limiter.isLockedOut("DEVICE-abc"))
        assertTrue(limiter.isLockedOut("device-ABC"))

        limiter.recordSuccess("DeViCe-AbC")
        assertFalse(limiter.isLockedOut("device-abc"))
        repeat(2) { limiter.recordFailure("DEVICE-ABC") }
        assertFalse(limiter.isLockedOut("device-abc"))
        limiter.recordFailure("device-abc")
        assertTrue(limiter.isLockedOut("DEVICE-ABC"))
        now += 1_000L
    }

    @Test
    fun lockoutExpiresAndFailureWindowResetsAfterExpiry() {
        var now = 1_000L
        val limiter = PinRateLimiter(maxFailures = 3, windowMs = 120_000L, lockoutMs = 20_000L, clock = { now })
        repeat(3) { limiter.recordFailure("peer-1") }
        assertTrue(limiter.isLockedOut("PEER-1"))

        now += 10_000L
        assertTrue(limiter.isLockedOut("peer-1"))

        now += 10_001L
        assertFalse("lockout must expire", limiter.isLockedOut("peer-1"))

                limiter.recordFailure("peer-1")
        assertFalse("failures after lockout expiry must start a fresh window, not lock immediately", limiter.isLockedOut("peer-1"))
    }

    @Test
    fun slidingWindowExpiryResetsFailureCount() {
        var now = 5_000L
        val limiter = PinRateLimiter(maxFailures = 3, windowMs = 60_000L, lockoutMs = 60_000L, clock = { now })
        limiter.recordFailure("peer-2")
        limiter.recordFailure("peer-2")
        now += 61_000L
        limiter.recordFailure("peer-2")
        limiter.recordFailure("peer-2")
        assertFalse(limiter.isLockedOut("peer-2"))
        limiter.recordFailure("peer-2")
        assertTrue(limiter.isLockedOut("peer-2"))
    }

    @Test
    fun expiredEntriesAreCleanedPeriodically() {
        var now = 100_000L
        val limiter = PinRateLimiter(maxFailures = 2, windowMs = 5_000L, lockoutMs = 3_000L, clock = { now })
        limiter.recordFailure("client-a")
        limiter.recordFailure("client-a")
        assertTrue(limiter.isLockedOut("client-a"))
        assertEquals(1, limiter.trackedKeyCount())

        now += 10_000L
        assertFalse(limiter.isLockedOut("client-a"))
        limiter.isLockedOut("another-key")
        assertEquals(0, limiter.trackedKeyCount())
    }

    @Test
    fun privateV4RuleKeepsExpectedRanges() {
        assertTrue(LanControlProtocol.isPrivateV4("192.168.1.5"))
        assertTrue(LanControlProtocol.isPrivateV4("10.0.0.2"))
        assertTrue(LanControlProtocol.isPrivateV4("172.16.1.1"))
        assertTrue(LanControlProtocol.isPrivateV4("169.254.1.2"))
        assertFalse(LanControlProtocol.isPrivateV4("8.8.8.8"))
        assertFalse(LanControlProtocol.isPrivateV4("172.32.0.1"))
        assertFalse(LanControlProtocol.isPrivateV4("192.168.001.2"))
    }

}
