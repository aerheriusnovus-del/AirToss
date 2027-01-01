package com.airtoss.android.service

object HandoffReleaseRules {
    const val SIGNAL_FRESHNESS_MS = 4_000L

    fun isReleaseReady(
        sessionStreaming: Boolean,
        stateActive: Boolean,
        sentPackets: Long,
        capturedFrames: Long,
        lastSignalElapsedMs: Long,
        nowElapsedMs: Long,
        captureFailed: Boolean,
        projectionEnded: Boolean
    ): Boolean {
        if (!sessionStreaming || !stateActive) return false
        if (sentPackets <= 0L || capturedFrames <= 0L) return false
        if (lastSignalElapsedMs <= 0L) return false
        val age = nowElapsedMs - lastSignalElapsedMs
        if (age < 0L || age > SIGNAL_FRESHNESS_MS) return false
        if (captureFailed || projectionEnded) return false
        return true
    }
}
