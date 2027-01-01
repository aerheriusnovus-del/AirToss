package com.airtoss.android.discovery

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class HomePodTxtParserTest {
    @Test
    fun parsesFlagsAndAggregatesStereoPairs() {
        assertFalse(HomePodTxtParser.isBusy(0x80404))
        assertTrue(HomePodTxtParser.isBusy(HomePodTxtParser.parseFlags("0x1a0404")))

        val devices = HomePodTxtParser.buildDevices(
            listOf(
                RawServiceRecord(
                    "LivingRoom-L",
                    "192.168.1.20",
                    7000,
                    mapOf("deviceid" to "AA:BB:CC:DD:EE:01", "model" to "AudioAccessory5,1", "gid" to "group-1", "gn" to "客厅")
                ),
                RawServiceRecord(
                    "LivingRoom-R",
                    "192.168.1.21",
                    7000,
                    mapOf("deviceid" to "AA:BB:CC:DD:EE:02", "model" to "AudioAccessory5,1", "gid" to "group-1", "gn" to "客厅")
                ),
                RawServiceRecord(
                    "Bedroom",
                    "192.168.1.22",
                    7000,
                    mapOf("deviceid" to "AA:BB:CC:DD:EE:03", "model" to "AudioAccessory5,1", "flags" to "0x20000")
                )
            )
        )

        assertEquals(2, devices.size)
        val pair = devices.first { it.isStereo }
        assertEquals(2, pair.members.size)
        val solo = devices.first { !it.isStereo }
        assertTrue(solo.busy)
    }

    @Test
    fun bareHexFlagsAndTsidStereoContract() {
        assertTrue(HomePodTxtParser.isBusy(HomePodTxtParser.parseFlags("20000")))
        assertFalse(HomePodTxtParser.isBusy(HomePodTxtParser.parseFlags("0x98404")))
        val devices = HomePodTxtParser.buildDevices(
            listOf(
                RawServiceRecord(
                    "Room-A", "192.168.1.31", 7000,
                    mapOf("deviceid" to "AA:01", "model" to "AudioAccessory5,1", "gid" to "g-uuid", "tsid" to "stable-tsid", "gpn" to "客厅立体声", "gn" to "旧名", "cn" to "0,1")
                ),
                RawServiceRecord(
                    "Room-B", "192.168.1.32", 7000,
                    mapOf("deviceid" to "AA:02", "model" to "AudioAccessory5,1", "gid" to "g-uuid", "tsid" to "stable-tsid", "gpn" to "客厅立体声", "cn" to "0,1")
                )
            )
        )
        assertEquals(1, devices.size)
        val pair = devices[0]
        assertEquals("stereo:stable-tsid", pair.id)
        assertEquals("g-uuid", pair.groupId)
        assertEquals("客厅立体声", pair.name)
        assertEquals(listOf(0, 1), pair.codecs)
    }
}
