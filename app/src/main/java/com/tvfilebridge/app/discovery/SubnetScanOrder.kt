package com.tvfilebridge.app.discovery

import kotlin.math.abs

/**
 * Which /24 blocks of the phone's subnet to sweep, likeliest first. Networks
 * wider than /24 (apartment and campus Wi-Fi is often /16) hand out addresses
 * across many blocks, so a PC can easily sit in a different one than the phone.
 */
object SubnetScanOrder {

    /**
     * Returns prefixes such as "172.20.7". The block of [hintHost] (the PC's
     * last known address) comes first, then the phone's own, then the rest by
     * distance from the phone's. Never wider than a /16.
     */
    @JvmStatic
    fun blocks(ownIp: String, prefixLength: Int, hintHost: String?): List<String> {
        val own = ownIp.split('.').mapNotNull { it.toIntOrNull() }
        if (own.size != 4) return emptyList()

        val span = 1 shl (24 - prefixLength.coerceIn(16, 24))
        val first = own[2] - own[2] % span
        val ordered = (first until first + span)
            .sortedBy { abs(it - own[2]) }
            .map { "${own[0]}.${own[1]}.$it" }

        val hint = hintHost?.substringBeforeLast('.')
        return if (hint != null && hint in ordered) listOf(hint) + (ordered - hint) else ordered
    }
}
