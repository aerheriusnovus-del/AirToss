package com.airtoss.android.lan

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class LanDiscoveryRulesTest {
    private fun entry(name: String, address: String, prefix: Int = 24, broadcast: String? = null) =
        LanAddressEntry(interfaceName = name, address = address, prefixLength = prefix, broadcast = broadcast)

    @Test
    fun parsesStrictIpv4AddressesOnly() {
        assertEquals(0xC0A8019DL, LanDiscoveryRules.parseIpv4("192.168.1.157")!!)
        assertEquals(0L, LanDiscoveryRules.parseIpv4("0.0.0.0")!!)
        assertEquals(0xFFFFFFFFL, LanDiscoveryRules.parseIpv4("255.255.255.255")!!)
        assertEquals(0x0A000001L, LanDiscoveryRules.parseIpv4(" 10.0.0.1 ")!!)
        assertNull(LanDiscoveryRules.parseIpv4(""))
        assertNull(LanDiscoveryRules.parseIpv4("192.168.1"))
        assertNull(LanDiscoveryRules.parseIpv4("192.168.1.256"))
        assertNull(LanDiscoveryRules.parseIpv4("192.168.01.1"))
        assertNull(LanDiscoveryRules.parseIpv4("192.168.1.-1"))
        assertNull(LanDiscoveryRules.parseIpv4("not-an-ip"))
        assertNull(LanDiscoveryRules.parseIpv4("192.168.1.1.1"))
    }

    @Test
    fun keepsPrivateAndLinkLocalLanRangesOnly() {
        assertTrue(LanDiscoveryRules.isLanIpv4("192.168.1.157"))
        assertTrue(LanDiscoveryRules.isLanIpv4("10.0.0.1"))
        assertTrue(LanDiscoveryRules.isLanIpv4("10.255.255.255"))
        assertTrue(LanDiscoveryRules.isLanIpv4("172.16.0.1"))
        assertTrue(LanDiscoveryRules.isLanIpv4("172.31.255.254"))
        assertTrue(LanDiscoveryRules.isLanIpv4("169.254.10.20"))
        // Boundary and disallowed ranges.
        assertFalse(LanDiscoveryRules.isLanIpv4("172.15.255.255"))
        assertFalse(LanDiscoveryRules.isLanIpv4("172.32.0.1"))
        assertFalse(LanDiscoveryRules.isLanIpv4("198.18.0.1"))
        assertFalse(LanDiscoveryRules.isLanIpv4("198.19.255.255"))
        assertFalse(LanDiscoveryRules.isLanIpv4("127.0.0.1"))
        assertFalse(LanDiscoveryRules.isLanIpv4("0.0.0.0"))
        assertFalse(LanDiscoveryRules.isLanIpv4("8.8.8.8"))
        assertFalse(LanDiscoveryRules.isLanIpv4("100.64.0.1"))
        assertFalse(LanDiscoveryRules.isLanIpv4("224.0.0.1"))
        assertFalse(LanDiscoveryRules.isLanIpv4(""))
    }

    @Test
    fun excludesVpnCellularAndVirtualInterfaces() {
        assertTrue(LanDiscoveryRules.isUsableInterfaceName("wlan0"))
        assertTrue(LanDiscoveryRules.isUsableInterfaceName("wlan1"))
        assertTrue(LanDiscoveryRules.isUsableInterfaceName("eth0"))
        assertTrue(LanDiscoveryRules.isUsableInterfaceName("swlan0"))
        assertTrue(LanDiscoveryRules.isUsableInterfaceName("br0"))
        for (name in listOf(
            "tun0", "TUN0", "tun", "tap0", "ppp0", "wg0", "utun3", "ipsec0", "vpn0",
            "tailscale0", "zt0", "zerotier0", "clash0", "mihomo0", "wireguard0",
            "rmnet_data0", "RMNET0", "ccmni0", "pdp0", "wwan0", "seth0", "clat4",
            "dummy0", "lo", "", "p2p-wlan0-0"
        )) {
            assertFalse("expected $name to be excluded", LanDiscoveryRules.isUsableInterfaceName(name))
        }
    }

    @Test
    fun computesDirectedSubnetBroadcasts() {
        assertEquals("192.168.1.255", LanDiscoveryRules.broadcastAddress("192.168.1.157", 24))
        assertEquals("192.168.1.255", LanDiscoveryRules.broadcastAddress("192.168.1.126", 24))
        assertEquals("10.255.255.255", LanDiscoveryRules.broadcastAddress("10.0.0.5", 8))
        assertEquals("172.16.15.255", LanDiscoveryRules.broadcastAddress("172.16.5.9", 20))
        assertEquals("192.168.1.255", LanDiscoveryRules.broadcastAddress("192.168.1.130", 25))
        assertEquals("192.168.1.3", LanDiscoveryRules.broadcastAddress("192.168.1.1", 30))
        assertEquals("169.254.255.255", LanDiscoveryRules.broadcastAddress("169.254.10.20", 16))
        assertNull(LanDiscoveryRules.broadcastAddress("192.168.1.1", 31))
        assertNull(LanDiscoveryRules.broadcastAddress("192.168.1.1", 32))
        assertNull(LanDiscoveryRules.broadcastAddress("192.168.1.1", 0))
        assertNull(LanDiscoveryRules.broadcastAddress("192.168.1.1", 33))
        assertNull(LanDiscoveryRules.broadcastAddress("not-an-ip", 24))
    }

    @Test
    fun pixelScenarioShowsOnlyWifiAddressAndProbesItsSubnetBroadcast() {
        // Pixel 8 Pro with FlClash TUN (198.18.0.1 and a 10.x TUN address) and mobile data:
        val entries = listOf(
            entry("wlan0", "192.168.1.157", 24, "192.168.1.255"),
            entry("tun0", "198.18.0.1", 30),
            entry("tun0", "10.134.96.238", 24),
            entry("rmnet_data0", "10.134.96.238", 24),
            entry("lo", "127.0.0.1", 8)
        )
        assertEquals(listOf("192.168.1.157"), LanDiscoveryRules.localIpv4(entries))
        assertEquals(listOf("192.168.1.255"), LanDiscoveryRules.directedBroadcastTargets(entries))
    }

    @Test
    fun filtersMixedAddressesAndPreservesOrderWithoutDuplicates() {
        val entries = listOf(
            entry("lo", "127.0.0.1", 8),
            entry("tun0", "198.18.0.1", 30),
            entry("wlan0", "192.168.1.157", 24),
            entry("wlan0", "192.168.1.157", 24),
            entry("eth0", "10.1.2.3", 8),
            entry("eth0", "172.16.0.5", 12),
            entry("eth0", "172.15.0.5", 16),
            entry("wlan0", "169.254.5.5", 16),
            entry("wlan0", "198.18.9.9", 24),
            entry("rmnet_data0", "10.10.10.10", 24),
            entry("wlan0", "8.8.8.8", 24)
        )
        assertEquals(
            listOf("192.168.1.157", "10.1.2.3", "172.16.0.5", "169.254.5.5"),
            LanDiscoveryRules.localIpv4(entries)
        )
    }

    @Test
    fun directedTargetsSkipTunnelsAndFallBackToProvidedBroadcast() {
        val entries = listOf(
            entry("wlan0", "192.168.1.157", 24),
            entry("eth0", "10.1.2.3", 8),
            entry("wlan0", "192.168.1.158", 24),
            entry("tun0", "198.18.0.1", 30),
            entry("rmnet_data0", "10.134.96.238", 24),
            entry("wlan1", "172.16.5.9", 20),
            entry("wlan2", "192.168.9.9", 32, "192.168.9.255"),
            entry("wlan3", "192.168.10.9", 32),
            entry("wlan4", "192.168.11.9", 31)
        )
        assertEquals(
            listOf("192.168.1.255", "10.255.255.255", "172.16.15.255", "192.168.9.255"),
            LanDiscoveryRules.directedBroadcastTargets(entries)
        )
        assertTrue(LanDiscoveryRules.directedBroadcastTargets(entries).none { it == "255.255.255.255" })
    }
}
