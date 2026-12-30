package com.tvfilebridge.app.clipboard

import android.content.Context
import java.util.UUID

/**
 * This phone's permanent ID, made once and sent with every message to a PC.
 * The PC recognises the phone by it, so the phone's IP and name can change
 * freely. It identifies, it does not prove: anyone on the network who reads it
 * could claim it.
 */
object DeviceIdentity {
    @Volatile
    var id: String = ""
        private set

    /** Call before anything can talk to a PC. */
    fun init(context: Context) {
        val prefs = context.getSharedPreferences("device_identity", Context.MODE_PRIVATE)
        id = prefs.getString("id", null)
            ?: UUID.randomUUID().toString().also { prefs.edit().putString("id", it).apply() }
    }
}
