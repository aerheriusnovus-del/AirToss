package com.airtoss.android.service

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class StreamRulesAndErrorsTest {
    private val baseReady = HandoffReleaseRules.isReleaseReady(
        sessionStreaming = true,
        stateActive = true,
        sentPackets = 120L,
        capturedFrames = 48_000L,
        lastSignalElapsedMs = 10_000L,
        nowElapsedMs = 11_500L,
        captureFailed = false,
        projectionEnded = false
    )

    @Test
    fun handoffReleasesOnlyForRealFreshSignalAndSentPackets() {
        assertTrue(baseReady)
        assertFalse(HandoffReleaseRules.isReleaseReady(true, true, 120, 100, 0L, 11_000L, false, false))
        assertFalse(HandoffReleaseRules.isReleaseReady(true, true, 0L, 100L, 10_000L, 11_000L, false, false))
        assertFalse(HandoffReleaseRules.isReleaseReady(true, true, 10L, 0L, 10_000L, 11_000L, false, false))
        assertFalse(HandoffReleaseRules.isReleaseReady(true, false, 10L, 100L, 10_000L, 11_000L, false, false))
        assertFalse(HandoffReleaseRules.isReleaseReady(false, true, 10L, 100L, 10_000L, 11_000L, false, false))
        assertFalse(HandoffReleaseRules.isReleaseReady(true, true, 10L, 100L, 5_000L, 11_000L, false, false))
        assertFalse(HandoffReleaseRules.isReleaseReady(true, true, 10L, 100L, 10_000L, 11_000L, true, false))
        assertFalse(HandoffReleaseRules.isReleaseReady(true, true, 10L, 100L, 10_000L, 11_000L, false, true))
    }

    @Test
    fun retryPolicyAndFriendlyMessagesAreActionable() {
        assertTrue(StreamErrorMapper.isRetryable("peer closed connection", "peer_closed"))
        assertTrue(StreamErrorMapper.isRetryable("SETUP read timeout", "read_timeout"))
        assertFalse(StreamErrorMapper.isRetryable("authentication tag mismatch", "authentication_failed"))
        assertFalse(StreamErrorMapper.isRetryable("bad json", "invalid_config"))

        val peerClosed = StreamError("peer closed connection")
        assertTrue(peerClosed.contains("断开") || peerClosed.contains("接管"))
        assertTrue(StreamErrorMapper.friendlyMessage("authentication tag mismatch", "authentication_failed").contains("认证"))
        assertTrue(StreamErrorMapper.friendlyMessage("control read timeout", "read_timeout").contains("超时"))
    }

    private fun StreamError(message: String): String = StreamErrorMapper.friendlyMessage(message, "peer_closed")
}
