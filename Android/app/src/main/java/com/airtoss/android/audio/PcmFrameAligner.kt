package com.airtoss.android.audio

class PcmFrameAligner(private val frameBytes: Int) {
    private var pending = ByteArray(0)

    init {
        require(frameBytes > 0) { "frameBytes must be positive" }
    }

    fun feed(input: ByteArray, count: Int): ByteArray {
        val safeCount = count.coerceIn(0, input.size)
        if (safeCount == 0 && pending.isEmpty()) return ByteArray(0)
        val combined = ByteArray(pending.size + safeCount)
        System.arraycopy(pending, 0, combined, 0, pending.size)
        System.arraycopy(input, 0, combined, pending.size, safeCount)
        val aligned = combined.size - (combined.size % frameBytes)
        pending = if (aligned < combined.size) combined.copyOfRange(aligned, combined.size) else ByteArray(0)
        return if (aligned > 0) combined.copyOfRange(0, aligned) else ByteArray(0)
    }
}
