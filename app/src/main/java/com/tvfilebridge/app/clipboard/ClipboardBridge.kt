package com.tvfilebridge.app.clipboard

import android.content.Context
import android.net.Uri
import android.os.Build
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.EncodeDefault
import kotlinx.serialization.ExperimentalSerializationApi
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder

@OptIn(ExperimentalSerializationApi::class)
@Serializable
private data class PushHeader(
    val type: String, // "text" or "image"
    val deviceName: String,
    val text: String? = null,
    val imageByteLength: Int = 0,
    @EncodeDefault val deviceId: String = DeviceIdentity.id,
)

private const val PUSH_TIMEOUT_MS = 120_000

sealed class PushResult {
    data object Success : PushResult()
    data class Failed(val reason: String) : PushResult()
}

/**
 * Phone-side client for the PC companion's clipboard-push protocol: a plain
 * TCP connection carrying [4-byte little-endian length][JSON header][payload
 * bytes], matching PcCompanion's ClipboardServer exactly. One-shot per push -
 * unlike CursorBridge's persistent socket, this only needs a short-lived
 * connection per share action, not a continuous high-frequency stream.
 */
class ClipboardBridge(
    private val context: Context,
    private val pcDiscovery: com.tvfilebridge.app.discovery.PcDiscovery,
    private val pcDeviceStore: PcDeviceStore,
) {

    private val json = Json { ignoreUnknownKeys = true }

    private suspend fun resolveDevice(device: PcDevice): PcDevice =
        PcConnectionResolver.resolve(device, pcDiscovery, pcDeviceStore)

    suspend fun pushText(device: PcDevice, text: String): PushResult = withContext(Dispatchers.IO) {
        val resolved = resolveDevice(device)
        runCatching {
            connectSocket(resolved.host, resolved.port).use { socket ->
                // Long enough to cover a first-time pairing approval, which
                // waits on the user actually noticing and clicking the PC's
                // Allow/Deny popup - a short timeout here previously reset
                // the connection (and so never actually recorded the pairing
                // on the PC side) if that took longer than a few seconds.
                socket.soTimeout = PUSH_TIMEOUT_MS
                val output = DataOutputStream(socket.getOutputStream())
                val header = PushHeader(type = "text", deviceName = Build.MODEL ?: "Android phone", text = text)
                writeHeader(output, header)
                readResponse(DataInputStream(socket.getInputStream()))
            }
        }.getOrElse {
            android.util.Log.e("ClipboardBridge", "pushText failed", it)
            PushResult.Failed(it.message ?: "Connection failed")
        }
    }

    /**
     * No-op "ping" push, used by the Reconnect action to test phone -> PC
     * reachability right now without touching the PC's clipboard.
     * ClipboardServer's ProcessPush has no "ping" case, but it (and the
     * caller around it) still writes the "ok" response unconditionally
     * afterward, so no PC-side change was needed for this to already work.
     */
    suspend fun ping(device: PcDevice, timeoutMs: Int = 5000): PushResult = withContext(Dispatchers.IO) {
        // Reconnect is asked for by hand, so it searches the whole subnet.
        val resolved = PcConnectionResolver.resolve(device, pcDiscovery, pcDeviceStore, maxBlocks = Int.MAX_VALUE)
        runCatching {
            connectSocket(resolved.host, resolved.port).use { socket ->
                socket.soTimeout = timeoutMs
                val output = DataOutputStream(socket.getOutputStream())
                val header = PushHeader(type = "ping", deviceName = Build.MODEL ?: "Android phone")
                writeHeader(output, header)
                readResponse(DataInputStream(socket.getInputStream()))
            }
        }.getOrElse {
            android.util.Log.e("ClipboardBridge", "ping failed", it)
            PushResult.Failed(it.message ?: "Connection failed")
        }
    }

    suspend fun pushImage(device: PcDevice, uri: Uri): PushResult = withContext(Dispatchers.IO) {
        val resolved = resolveDevice(device)
        runCatching {
            val bytes = context.contentResolver.openInputStream(uri)?.use { it.readBytes() }
                ?: return@runCatching PushResult.Failed("Could not read image")

            connectSocket(resolved.host, resolved.port).use { socket ->
                socket.soTimeout = PUSH_TIMEOUT_MS
                val output = DataOutputStream(socket.getOutputStream())
                val header = PushHeader(
                    type = "image",
                    deviceName = Build.MODEL ?: "Android phone",
                    imageByteLength = bytes.size,
                )
                writeHeader(output, header)
                output.write(bytes)
                output.flush()
                readResponse(DataInputStream(socket.getInputStream()))
            }
        }.getOrElse {
            android.util.Log.e("ClipboardBridge", "pushImage failed", it)
            PushResult.Failed(it.message ?: "Connection failed")
        }
    }

    private fun writeHeader(output: DataOutputStream, header: PushHeader) {
        val headerJson = json.encodeToString(header)
        android.util.Log.d("ClipboardBridge", "sending header: $headerJson")
        val headerBytes = headerJson.toByteArray(Charsets.UTF_8)
        val lengthBytes = ByteBuffer.allocate(4).order(ByteOrder.LITTLE_ENDIAN).putInt(headerBytes.size).array()
        output.write(lengthBytes)
        output.write(headerBytes)
        output.flush()
    }

    private fun readResponse(input: DataInputStream): PushResult {
        val lengthBytes = ByteArray(4)
        input.readFully(lengthBytes)
        val length = ByteBuffer.wrap(lengthBytes).order(ByteOrder.LITTLE_ENDIAN).int
        if (length <= 0 || length > 1_000_000) return PushResult.Failed("Invalid response")
        val responseBytes = ByteArray(length)
        input.readFully(responseBytes)
        val status = String(responseBytes, Charsets.UTF_8)
        return if (status == "ok") PushResult.Success else PushResult.Failed(status)
    }
}
