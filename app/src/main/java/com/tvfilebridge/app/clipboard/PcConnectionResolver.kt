package com.tvfilebridge.app.clipboard

import android.os.Build
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.withContext
import kotlinx.serialization.EncodeDefault
import kotlinx.serialization.ExperimentalSerializationApi
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder

@OptIn(ExperimentalSerializationApi::class)
@Serializable
private data class WhoamiHeader(
    val type: String = "whoami",
    val deviceName: String,
    @EncodeDefault val deviceId: String = DeviceIdentity.id,
)

private const val WHOAMI_TIMEOUT_MS = 800
// encodeDefaults = true is required here - kotlinx.serialization's default
// Json{} silently OMITS any field equal to its declared default value, and
// `type` always equals its default ("whoami") since nothing ever overrides
// it. Without this, the PC never actually received a "type" field at all,
// PushHeader.Type defaulted to "" on the C# side, and the request fell
// through to the normal (already-paired) push path instead of the whoami
// handler - which is exactly why this returned "ok" instead of the PC's
// name, with no error anywhere to signal the mismatch.
private val json = Json { ignoreUnknownKeys = true; encodeDefaults = true }

/** Timeout for the data-transfer connection itself, as opposed to the short WHOAMI_TIMEOUT_MS used only for rediscovery probes - generous since a real push/pull/browse connection is expected to actually transfer data afterward, not just check reachability. */
private const val CONNECT_TIMEOUT_MS = 5000

/**
 * Socket(host, port)'s single-arg constructor connects immediately using
 * the platform's own default TCP connect timeout (tens of seconds) rather
 * than anything this app controls. Against a genuinely unreachable stale
 * IP - exactly the case PcConnectionResolver exists to recover from - a
 * caller that still used the single-arg constructor for its real
 * data-transfer connection (after resolve() already gave up and returned
 * the device unchanged) could still hang far longer than any UI timeout,
 * or on some networks fail fast with a misleading-looking stack trace
 * that made it look like resolution itself was broken when the actual bug
 * was this blocking constructor further down the call chain. Every PC
 * client (ClipboardBridge, PcFileRepository, PcFileTransferManager,
 * PcScreenshotRequester) uses this instead of `Socket(host, port)` directly.
 */
fun connectSocket(host: String, port: Int, timeoutMs: Int = CONNECT_TIMEOUT_MS): Socket {
    val socket = Socket()
    socket.connect(InetSocketAddress(host, port), timeoutMs)
    return socket
}

/** What a PC says about itself. [id] is null from a PC Companion too old to have one. */
@Serializable
data class PcIdentity(val name: String, val id: String? = null)

/**
 * Shared by every phone-side PC client. A saved PC's IP is only the last place
 * it was seen: resolve() checks that the same PC still answers there, and
 * otherwise searches the subnet for it by its permanent ID (PcDiscovery plus a
 * "whoami" to each hit). ClipboardServer answers whoami before pairing, so a
 * background search never raises the approval popup.
 */
object PcConnectionResolver {

    suspend fun resolve(
        device: PcDevice,
        discovery: com.tvfilebridge.app.discovery.PcDiscovery,
        store: PcDeviceStore,
        maxBlocks: Int = com.tvfilebridge.app.discovery.QUICK_SCAN_BLOCKS,
    ): PcDevice =
        withContext(Dispatchers.IO) {
            val here = whoami(device.host, device.port)
            // A PC without a saved ID is taken at its saved address, as before.
            if (here != null && (device.pcId == null || here.id == null || here.id == device.pcId)) {
                if (device.pcId == null && here.id != null && here.name == device.savedName) {
                    store.setPcId(device.id, here.id)
                }
                return@withContext device
            }

            var found: Pair<String, PcIdentity>? = null
            discovery.scan(hintHost = device.host, port = device.port, maxBlocks = maxBlocks) { hits ->
                found = hits.firstNotNullOfOrNull { hit ->
                    whoami(hit.host, device.port)?.takeIf { device.isSamePc(it) }?.let { hit.host to it }
                }
                found != null
            }
            val (host, identity) = found ?: return@withContext device
            store.updateHost(device.id, host)
            identity.id?.let { store.setPcId(device.id, it) }
            device.copy(host = host, pcId = identity.id ?: device.pcId)
        }

    /**
     * For a message arriving FROM a PC: its address is right there, so no scan
     * is needed. The message is only a hint, a saved PC is moved after the
     * sender answers whoami as that PC.
     */
    suspend fun adoptAddress(senderHost: String, senderName: String, senderId: String?, store: PcDeviceStore) =
        withContext(Dispatchers.IO) {
            val candidates = store.devices.first().filter {
                if (it.pcId != null) it.pcId == senderId && it.host != senderHost
                else it.savedName == senderName && (senderId != null || it.host != senderHost)
            }
            for (device in candidates) {
                val sender = whoami(senderHost, device.port) ?: continue
                if (!device.isSamePc(sender)) continue
                // Without an ID on file, don't abandon an address that still works.
                if (device.pcId == null && device.host != senderHost && whoami(device.host, device.port) != null) continue
                store.updateHost(device.id, senderHost)
                sender.id?.let { store.setPcId(device.id, it) }
            }
        }

    // The PC's own name, captured at add time, so renaming the device on the
    // phone doesn't break matching. [name] covers devices saved before that.
    private val PcDevice.savedName: String get() = identityName ?: name

    private fun PcDevice.isSamePc(other: PcIdentity): Boolean =
        if (pcId != null && other.id != null) pcId == other.id else other.name == savedName

    /**
     * Also used when a PC is added or edited, to record its name and ID.
     * connect() takes an explicit timeout, the platform default would stall on
     * a stale address for far longer than anyone waits.
     */
    fun whoami(host: String, port: Int): PcIdentity? = runCatching {
        Socket().use { socket ->
            socket.connect(InetSocketAddress(host, port), WHOAMI_TIMEOUT_MS)
            socket.soTimeout = WHOAMI_TIMEOUT_MS
            val output = DataOutputStream(socket.getOutputStream())
            val headerJson = json.encodeToString(WhoamiHeader(deviceName = Build.MODEL ?: "Android phone"))
            val headerBytes = headerJson.toByteArray(Charsets.UTF_8)
            val lengthBytes = ByteBuffer.allocate(4).order(ByteOrder.LITTLE_ENDIAN).putInt(headerBytes.size).array()
            output.write(lengthBytes)
            output.write(headerBytes)
            output.flush()

            val input = DataInputStream(socket.getInputStream())
            val responseLengthBytes = ByteArray(4)
            input.readFully(responseLengthBytes)
            val length = ByteBuffer.wrap(responseLengthBytes).order(ByteOrder.LITTLE_ENDIAN).int
            if (length <= 0 || length > 1_000_000) return@runCatching null
            val bytes = ByteArray(length)
            input.readFully(bytes)
            parseIdentity(String(bytes, Charsets.UTF_8))
        }
    }.getOrNull()

    // Older PC Companions answer with the bare name.
    private fun parseIdentity(reply: String): PcIdentity =
        if (reply.startsWith("{")) json.decodeFromString<PcIdentity>(reply) else PcIdentity(reply)
}
