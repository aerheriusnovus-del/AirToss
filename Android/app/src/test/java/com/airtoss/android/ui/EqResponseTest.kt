package com.airtoss.android.ui

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.math.abs

class EqResponseTest {
    @Test
    fun flatGainsProduceFlatZeroDbCurve() {
        val curve = eqFrequencyResponse(FloatArray(11))
        assertEquals(96, curve.size)
        assertTrue(curve.first().first in 27.5..28.5)
        assertTrue(curve.last().first in 17900.0..18100.0)
        for ((freq, db) in curve) {
            assertTrue(freq.isFinite() && db.isFinite())
            assertTrue("expected 0 dB at $freq Hz, got $db", abs(db) < 0.05)
        }
    }

    @Test
    fun preampShiftsCurveUniformly() {
        val gains = FloatArray(11)
        gains[0] = -4f
        for ((_, db) in eqFrequencyResponse(gains)) {
            assertEquals(-4.0, db, 0.05)
        }
    }

    @Test
    fun band6IsOneKilohertzPeakingFilter() {
        val gains = FloatArray(11)
        gains[6] = 6f
        val curve = eqFrequencyResponse(gains)
        val nearest1k = curve.minBy { abs(it.first - 1000.0) }
        assertEquals(6.0, nearest1k.second, 0.3)
        val nearest32 = curve.minBy { abs(it.first - 32.0) }
        assertTrue(abs(nearest32.second) < 0.5)
    }

    @Test
    fun extremeAndInvalidInputsNeverProduceNaN() {
        val badInputs = listOf(
            FloatArray(0),
            floatArrayOf(1f, 2f, 3f),
            FloatArray(11) { Float.NaN },
            FloatArray(11) { Float.POSITIVE_INFINITY },
            FloatArray(11) { Float.NEGATIVE_INFINITY },
            FloatArray(11) { 500f },
            FloatArray(11) { -500f }
        )
        val rates = listOf(48000.0, 0.0, -1.0, Double.NaN)
        for (input in badInputs) {
            for (sr in rates) {
                val curve = eqFrequencyResponse(input, sr)
                assertEquals(96, curve.size)
                assertTrue(curve.all { it.first.isFinite() && it.second.isFinite() })
            }
        }
    }

    @Test
    fun strictIpv4AcceptsOnlyFourOctetsInRange() {
        assertTrue(isStrictIpv4("192.168.1.20"))
        assertTrue(isStrictIpv4("10.0.0.0"))
        assertTrue(isStrictIpv4("255.255.255.255"))
        val invalid = listOf(
            "", "abc", "192.168.1", "1.2.3.4.5", "256.0.0.1", "-1.0.0.1",
            "1.2.3.", ".1.2.3", "1..2.3", " 192.168.1.1", "192.168.1.1 ",
            "1.2.3.a", "1e2.3.4.5", "99999999999.1.1.1"
        )
        for (text in invalid) {
            assertFalse("expected invalid IPv4: $text", isStrictIpv4(text))
        }
    }
}
