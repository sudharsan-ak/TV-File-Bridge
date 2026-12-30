package com.tvfilebridge.app.ui.settings

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import android.util.Log
import com.tvfilebridge.app.connection.AdbConnectionManager
import com.tvfilebridge.app.connection.ConnectionState
import com.tvfilebridge.app.connection.FailureReason
import com.tvfilebridge.app.connection.TvReconnector
import com.tvfilebridge.app.remote.SonyAuthStore
import com.tvfilebridge.app.cursor.TV_COMPANION_ACCESSIBILITY_SERVICE
import com.tvfilebridge.app.cursor.TvCompanionInstaller
import com.tvfilebridge.app.data.DeviceStore
import com.tvfilebridge.app.data.SavedDevice
import com.tvfilebridge.app.data.WakeSchedule
import com.tvfilebridge.app.data.WakeScheduleStore
import com.tvfilebridge.app.discovery.DiscoveredDevice
import com.tvfilebridge.app.discovery.TvDiscovery
import com.tvfilebridge.app.remote.RemoteControlRepository
import com.tvfilebridge.app.remote.WakeAlarmScheduler
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.launch

data class SettingsUiState(
    val devices: List<SavedDevice> = emptyList(),
    val activeDeviceId: String? = null,
    val connectionState: ConnectionState = ConnectionState.Disconnected,
    // Every currently-tracked device's own state, keyed by device id - a TV
    // and a Fire Stick can each show "Connected" here at once, independent
    // of which one is active (connectionState/connectionManager.state).
    val connectionStates: Map<String, ConnectionState> = emptyMap(),
    val wakeSchedules: List<WakeSchedule> = emptyList(),
)

data class DiscoveryUiState(
    val isScanning: Boolean = false,
    val results: List<DiscoveredDevice> = emptyList(),
    val hasScanned: Boolean = false,
)

class SettingsViewModel(
    private val connectionManager: AdbConnectionManager,
    private val deviceStore: DeviceStore,
    private val tvDiscovery: TvDiscovery,
    private val remoteControlRepository: RemoteControlRepository,
    private val tvCompanionInstaller: TvCompanionInstaller,
    private val wakeScheduleStore: WakeScheduleStore,
    private val wakeAlarmScheduler: WakeAlarmScheduler,
    private val tvReconnector: TvReconnector,
    private val sonyAuthStore: SonyAuthStore,
) : ViewModel() {

    val uiState: StateFlow<SettingsUiState> = combine(
        deviceStore.devices,
        deviceStore.activeDeviceId,
        connectionManager.state,
        connectionManager.connectionsState,
        wakeScheduleStore.schedules,
    ) { devices, activeId, connectionState, connectionStates, wakeSchedules ->
        SettingsUiState(devices, activeId, connectionState, connectionStates, wakeSchedules)
    }.stateIn(viewModelScope, SharingStarted.WhileSubscribed(5000), SettingsUiState())

    fun canScheduleExactAlarms(): Boolean = wakeAlarmScheduler.canScheduleExactAlarms()

    fun addWakeScheduleGroup(daysOfWeek: Set<Int>, hour: Int, minute: Int) {
        viewModelScope.launch {
            val newSchedules = wakeScheduleStore.addGroup(daysOfWeek, hour, minute)
            newSchedules.forEach { wakeAlarmScheduler.schedule(it) }
        }
    }

    fun setWakeScheduleGroupEnabled(groupId: String, currentRows: List<WakeSchedule>, enabled: Boolean) {
        viewModelScope.launch {
            wakeScheduleStore.setGroupEnabled(groupId, enabled)
            currentRows.forEach { wakeAlarmScheduler.schedule(it.copy(enabled = enabled)) }
        }
    }

    fun updateWakeScheduleGroup(groupId: String, oldRows: List<WakeSchedule>, daysOfWeek: Set<Int>, hour: Int, minute: Int) {
        viewModelScope.launch {
            oldRows.forEach { wakeAlarmScheduler.cancel(it.id) }
            val newSchedules = wakeScheduleStore.replaceGroup(groupId, daysOfWeek, hour, minute)
            newSchedules.forEach { wakeAlarmScheduler.schedule(it) }
        }
    }

    fun deleteWakeScheduleGroup(groupId: String, rows: List<WakeSchedule>) {
        viewModelScope.launch {
            rows.forEach { wakeAlarmScheduler.cancel(it.id) }
            wakeScheduleStore.deleteGroup(groupId)
        }
    }

    private val _discoveryState = MutableStateFlow(DiscoveryUiState())
    val discoveryState: StateFlow<DiscoveryUiState> = _discoveryState.asStateFlow()

    fun scanForDevices() {
        viewModelScope.launch {
            _discoveryState.value = DiscoveryUiState(isScanning = true)
            val results = tvDiscovery.scan()
            _discoveryState.value = DiscoveryUiState(isScanning = false, results = results, hasScanned = true)
        }
    }

    fun clearDiscovery() {
        _discoveryState.value = DiscoveryUiState()
    }

    fun addDevice(name: String, host: String, port: Int) {
        viewModelScope.launch {
            deviceStore.addDevice(name, host, port)
        }
    }

    fun editDevice(device: SavedDevice, name: String, host: String, port: Int) {
        viewModelScope.launch {
            val moved = host != device.host || port != device.port
            if (moved) connectionManager.disconnectDevice(device.id)
            // The MAC stays: this is the same TV, so a mistyped address is still recoverable.
            deviceStore.updateDevice(device.copy(name = name, host = host, port = port))
            sonyAuthStore.move(device.host, host)
        }
    }

    fun deleteDevice(id: String) {
        viewModelScope.launch {
            connectionManager.disconnectDevice(id)
            deviceStore.deleteDevice(id)
        }
    }

    fun connectTo(device: SavedDevice) {
        viewModelScope.launch {
            val success = tvReconnector.connect(device)
            if (success) {
                deviceStore.markConnected(device.id)
                // Read every time: it can differ per network, and reconnecting relies on it.
                remoteControlRepository.fetchMacAddress()
                    .onSuccess { mac -> if (mac != null) deviceStore.updateMacAddress(device.id, mac) }
                    .onFailure { Log.w("SettingsViewModel", "Could not read TV MAC: ${it.message}") }
                if (tvCompanionInstaller.isInstalled()) {
                    remoteControlRepository.ensureCursorAccessibilityEnabled(TV_COMPANION_ACCESSIBILITY_SERVICE)
                }
            }
        }
    }

    fun disconnect(id: String) {
        connectionManager.disconnectDevice(id)
        if (uiState.value.activeDeviceId == id) {
            viewModelScope.launch { deviceStore.setActiveDevice(null) }
        }
    }

    /** Switches which already-connected device Remote's commands (and Files/Transfers) target - instant, no reconnect. */
    fun setActive(id: String) {
        connectionManager.setActive(id)
        viewModelScope.launch { deviceStore.setActiveDevice(id) }
    }
}

fun hintForFailure(reason: FailureReason): String = when (reason) {
    FailureReason.CONNECTION_REFUSED ->
        "Connection refused. On the TV: Settings → System → About → Status shows the IP; " +
            "if ADB won't connect, toggle Developer options → Network debugging (or USB debugging) off/on."
    FailureReason.TIMEOUT ->
        "Connection timed out. Check the TV is on and on the same Wi-Fi network, and that the IP is correct."
    FailureReason.AUTH_REJECTED ->
        "The TV rejected this device's key. Check the TV screen for an \"Allow USB debugging?\" prompt " +
            "and tap Always allow, or re-check Developer options → USB debugging."
    FailureReason.UNKNOWN_HOST ->
        "Couldn't resolve that address. Double-check the IP."
    FailureReason.ALREADY_IN_USE ->
        "Only one ADB client can connect at a time. If your laptop is connected to this TV, disconnect it there first."
    FailureReason.UNKNOWN ->
        "Couldn't connect. Check the TV is on, on the same Wi-Fi, and the IP/port are correct."
}
