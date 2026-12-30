package com.tvfilebridge.app.discovery

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.wifi.WifiManager
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.withContext
import java.net.Inet4Address
import java.net.InetSocketAddress
import java.net.Socket

data class DiscoveredPc(val host: String)

private const val PC_CLIPBOARD_PORT = 58821
private const val PER_HOST_TIMEOUT_MS = 400
private const val BLOCKS_AT_ONCE = 2

/** Blocks swept by the automatic check before a push, a few seconds at most so an offline PC doesn't stall the push for a minute. */
const val QUICK_SCAN_BLOCKS = 16

/**
 * Finds PC Companion's clipboard server (port 58821, see
 * pc-companion/ClipboardServer.cs) by trying a TCP connect on every address of
 * the Wi-Fi subnet, one /24 block at a time in SubnetScanOrder's order. An
 * open port is only a candidate, callers confirm it with "whoami".
 */
class PcDiscovery(private val context: Context) {

    // Each probe blocks a thread while it waits, and Dispatchers.IO's default
    // of 64 would make a wide subnet take minutes.
    @OptIn(ExperimentalCoroutinesApi::class)
    private val probeDispatcher = Dispatchers.IO.limitedParallelism(BLOCKS_AT_ONCE * 254)

    /**
     * Calls [onHits] with the listening hosts as each group of blocks finishes,
     * and stops as soon as it returns true.
     */
    suspend fun scan(
        hintHost: String? = null,
        port: Int = PC_CLIPBOARD_PORT,
        maxBlocks: Int = Int.MAX_VALUE,
        onHits: suspend (List<DiscoveredPc>) -> Boolean,
    ) = withContext(Dispatchers.IO) {
        val (ownIp, prefixLength) = wifiAddress() ?: return@withContext
        val blocks = SubnetScanOrder.blocks(ownIp, prefixLength, hintHost).take(maxBlocks)

        for (group in blocks.chunked(BLOCKS_AT_ONCE)) {
            val hits = group.flatMap { block -> (1..254).map { "$block.$it" } }
                .map { host -> async(probeDispatcher) { host.takeIf { isPortOpen(it, port) } } }
                .awaitAll()
                .filterNotNull()
                .map { DiscoveredPc(it) }
            if (hits.isNotEmpty() && onHits(hits)) break
        }
    }

    private fun isPortOpen(host: String, port: Int): Boolean {
        return try {
            Socket().use { socket ->
                socket.connect(InetSocketAddress(host, port), PER_HOST_TIMEOUT_MS)
                true
            }
        } catch (e: Exception) {
            false
        }
    }

    /** The phone's Wi-Fi address and prefix length, looking past a VPN if one is active. */
    @Suppress("DEPRECATION")
    private fun wifiAddress(): Pair<String, Int>? {
        val connectivity = context.getSystemService(ConnectivityManager::class.java)
        val fromLink = connectivity?.allNetworks
            ?.filter { network ->
                val capabilities = connectivity.getNetworkCapabilities(network) ?: return@filter false
                capabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) &&
                    !capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
            }
            ?.flatMap { connectivity.getLinkProperties(it)?.linkAddresses.orEmpty() }
            ?.firstOrNull { it.address is Inet4Address }
        if (fromLink != null) return fromLink.address.hostAddress.orEmpty() to fromLink.prefixLength

        // No link details, assume an ordinary /24.
        val wifiManager = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
        val ip = wifiManager?.connectionInfo?.ipAddress ?: return null
        if (ip == 0) return null
        return "${ip and 0xFF}.${ip shr 8 and 0xFF}.${ip shr 16 and 0xFF}.${ip shr 24 and 0xFF}" to 24
    }
}
