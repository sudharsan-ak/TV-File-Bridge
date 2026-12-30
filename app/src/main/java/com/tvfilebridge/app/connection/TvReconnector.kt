package com.tvfilebridge.app.connection

import com.tvfilebridge.app.data.DeviceStore
import com.tvfilebridge.app.data.SavedDevice
import com.tvfilebridge.app.discovery.PcDiscovery
import com.tvfilebridge.app.remote.SonyAuthStore

/**
 * Connects to a saved TV even if its IP changed. A TV is recognized by two
 * things: it already allows this phone's key (checked without prompting, see
 * AdbKnownCheck, so other people's TVs never show a dialog) and it has the MAC
 * address recorded at the last connect.
 */
class TvReconnector(
    private val connectionManager: AdbConnectionManager,
    private val deviceStore: DeviceStore,
    private val discovery: PcDiscovery,
    private val sonyAuthStore: SonyAuthStore,
) {
    suspend fun connect(device: SavedDevice): Boolean {
        // Nothing to recognize it by until it has been connected once.
        val mac = device.macAddress
            ?: return connectionManager.connectSuspending(device.id, device.host, device.port)

        connectionManager.showSearching(device.id, device.host)
        val known = connectionManager.isKnown(device.host, device.port)
        if (known && connectionManager.hasMac(device.host, device.port, mac)) {
            return connectionManager.connectSuspending(device.id, device.host, device.port)
        }

        var found: String? = null
        discovery.scan(hintHost = device.host, port = device.port) { hits ->
            found = hits.map { it.host }.firstOrNull { host ->
                host != device.host &&
                    connectionManager.isKnown(host, device.port) &&
                    connectionManager.hasMac(host, device.port, mac)
            }
            found != null
        }

        val host = found
        if (host != null) {
            deviceStore.updateDevice(device.copy(host = host))
            sonyAuthStore.move(device.host, host)
            return connectionManager.connectSuspending(device.id, host, device.port)
        }

        // Something that knows us but is a different TV now holds the old address.
        if (known) {
            connectionManager.showNotFound(device.id, device.host)
            return false
        }
        // Not found: an ordinary connect, which reports why, and lets the TV ask
        // again if it has forgotten this phone.
        return connectionManager.connectSuspending(device.id, device.host, device.port)
    }
}
