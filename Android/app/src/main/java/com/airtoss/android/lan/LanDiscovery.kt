package com.airtoss.android.lan

/**
 * One IPv4 address snapshot, kept independent of Android framework classes so the LAN address
 * filtering and directed-broadcast rules can be covered by plain JVM unit tests.
 */
internal data class LanAddressEntry(
    val interfaceName: String,
    val address: String,
    val prefixLength: Int = 24,
    val broadcast: String? = null
)

/**
 * Pure rules used by [LanPeerClient] to decide which local addresses are real LAN addresses and
 * which directed subnet broadcasts to probe.
 *
 * VPN/TUN, cellular and other virtual interfaces are excluded: they are not reachable from the
 * home LAN, and the TUN address (for example 198.18.0.1) must not be shown as a hub address.
 */
internal object LanDiscoveryRules {
    private val tunnelPrefixes = listOf(
        "tun", "tap", "ppp", "wg", "utun", "ipsec", "vpn", "tailscale", "zt", "zerotier",
        "clash", "mihomo", "nekobox", "nekoray", "wireguard", "gre", "sit", "ip6tnl",
        "ip6gre", "vti", "xfrm", "dummy", "ifb", "v4tun", "v4-", "clat", "p2p"
    )
    private val cellularPrefixes = listOf("rmnet", "ccmni", "pdp", "wwan", "seth")

    /** Interface names that can carry a real Wi-Fi/Ethernet LAN address. */
    fun isUsableInterfaceName(interfaceName: String): Boolean {
        val name = interfaceName.trim().lowercase()
        if (name.isEmpty()) return false
        if (name == "lo" || name.startsWith("loopback")) return false
        if (tunnelPrefixes.any { name.startsWith(it) }) return false
        if (cellularPrefixes.any { name.startsWith(it) }) return false
        return true
    }

    /** Parses a strict dotted-quad IPv4 address, rejecting leading zeros and out-of-range octets. */
    fun parseIpv4(text: String): Long? {
        val parts = text.trim().split('.')
        if (parts.size != 4) return null
        var value = 0L
        for (part in parts) {
            if (part.isEmpty() || part.length > 3 || part.any { it !in '0'..'9' }) return null
            if (part.length > 1 && part.startsWith('0')) return null
            val octet = part.toIntOrNull() ?: return null
            if (octet !in 0..255) return null
            value = (value shl 8) or octet.toLong()
        }
        return value
    }

    fun formatIpv4(value: Long): String =
        "${(value ushr 24) and 0xFF}.${(value ushr 16) and 0xFF}.${(value ushr 8) and 0xFF}.${value and 0xFF}"

    /**
     * RFC 1918 private addresses and 169.254 link-local only. Loopback, 198.18.0.0/15 benchmark
     * addresses (used by VPN TUNs), multicast and public addresses are rejected.
     */
    fun isLanIpv4(text: String): Boolean {
        val value = parseIpv4(text) ?: return false
        val first = ((value ushr 24) and 0xFF).toInt()
        val second = ((value ushr 16) and 0xFF).toInt()
        if (first == 10) return true
        if (first == 172 && second in 16..31) return true
        if (first == 192 && second == 168) return true
        if (first == 169 && second == 254) return true
        return false
    }

    /**
     * Directed subnet broadcast for an address/prefix (for example 192.168.1.157/24 ->
     * 192.168.1.255). Returns null for /0, /31 and /32 where no subnet broadcast exists.
     */
    fun broadcastAddress(ip: String, prefixLength: Int): String? {
        if (prefixLength !in 1..30) return null
        val value = parseIpv4(ip) ?: return null
        val hostMask = (1L shl (32 - prefixLength)) - 1L
        return formatIpv4(value or hostMask)
    }

    fun lanEntries(entries: List<LanAddressEntry>): List<LanAddressEntry> =
        entries.filter { isUsableInterfaceName(it.interfaceName) && isLanIpv4(it.address) }

    fun localIpv4(entries: List<LanAddressEntry>): List<String> =
        lanEntries(entries).map { it.address.trim() }.distinct()

    /**
     * Directed broadcast targets for every usable LAN interface. The interface-provided broadcast
     * is only used as a fallback when the prefix length is unavailable.
     */
    fun directedBroadcastTargets(entries: List<LanAddressEntry>): List<String> {
        val targets = LinkedHashSet<String>()
        for (entry in lanEntries(entries)) {
            val ip = entry.address.trim()
            val target = broadcastAddress(ip, entry.prefixLength)
                ?: entry.broadcast?.trim()?.takeIf { parseIpv4(it) != null && it != ip }
                ?: continue
            if (target != ip) targets.add(target)
        }
        return targets.toList()
    }
}
