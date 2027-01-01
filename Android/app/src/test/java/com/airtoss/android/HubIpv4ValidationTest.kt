package com.airtoss.android

import com.airtoss.android.ui.isHubIpv4
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class HubIpv4ValidationTest {
    @Test
    fun validIpv4AddressesAreAccepted() {
        assertTrue(isHubIpv4("0.0.0.0"))
        assertTrue(isHubIpv4("192.168.1.126"))
        assertTrue(isHubIpv4("255.255.255.255"))
        assertTrue(isHubIpv4(" 10.0.0.2 "))
    }

    @Test
    fun malformedIpv4AddressesAreRejected() {
        assertFalse(isHubIpv4(""))
        assertFalse(isHubIpv4("192.168.1"))
        assertFalse(isHubIpv4("192.168.1.1.2"))
        assertFalse(isHubIpv4("256.1.1.1"))
        assertFalse(isHubIpv4("192.168.01.1"))
        assertFalse(isHubIpv4("192.168.1.-1"))
        assertFalse(isHubIpv4("a.b.c.d"))
    }
}
