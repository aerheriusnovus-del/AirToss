package com.airtoss.android.model

import org.junit.Assert.assertEquals
import org.junit.Test

class EqPresetTest {
    @Test
    fun presetsHave11BandsAndClampOutOfRangeValues() {
        for (preset in EqPreset.PRESETS) {
            assertEquals(11, preset.gains11.size)
        }
        val clamped = EqPreset.clamp(floatArrayOf(20f, -25f, Float.NaN, 3.5f))
        assertEquals(11, clamped.size)
        assertEquals(12f, clamped[0], 0.001f)
        assertEquals(-12f, clamped[1], 0.001f)
        assertEquals(0f, clamped[2], 0.001f)
        assertEquals(3.5f, clamped[3], 0.001f)
    }
}
