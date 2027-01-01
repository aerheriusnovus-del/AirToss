package com.airtoss.android.audio

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.Random

class PcmFrameAlignerTest {
    @Test
    fun arbitraryByteSplitsKeepStereoFramesAndByteOrder() {
        val original = ByteArray(40_003) { (it * 31 % 251).toByte() }
        val aligner = PcmFrameAligner(4)
        val received = java.io.ByteArrayOutputStream()
        val random = Random(42)
        var pos = 0
        while (pos < original.size) {
            val n = minOf(original.size - pos, random.nextInt(19) + 1)
            val chunk = original.copyOfRange(pos, pos + n)
            val out = aligner.feed(chunk, chunk.size)
            assertEquals(0, out.size % 4)
            received.write(out)
            pos += n
        }
        val result = received.toByteArray()
        val expectedLength = original.size - (original.size % 4)
        assertEquals(expectedLength, result.size)
        assertArrayEquals(original.copyOf(expectedLength), result)
    }

    @Test
    fun oddTailDoesNotCorruptNextLeftRightPair() {
        val aligner = PcmFrameAligner(4)
        val first = byteArrayOf(1, 2, 3, 4, 5)
        val out1 = aligner.feed(first, first.size)
        assertArrayEquals(byteArrayOf(1, 2, 3, 4), out1)
        val out2 = aligner.feed(byteArrayOf(6, 7, 8, 9, 10, 11), 6)
        assertArrayEquals(byteArrayOf(5, 6, 7, 8), out2)
        assertTrue(aligner.feed(byteArrayOf(12), 0).isEmpty())
    }
}
