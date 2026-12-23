package com.airwave.sender

import android.net.Network
import java.net.DatagramSocket
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.UUID

object Protocol {
    const val UDP_DISCOVERY_PORT = 48910
    const val TCP_AUDIO_PORT = 48911
    const val MAGIC = 0x504C5741 // "AWLP" little-endian
    const val VERSION: Byte = 1
    const val FLAG_AUDIO: Byte = 0
    const val FLAG_META: Byte = 1
    const val FLAG_PING: Byte = 2
    const val FLAG_VOLUME: Byte = 3
    const val HEADER_SIZE = 20

    val BT_SERVICE_UUID: UUID = UUID.fromString("8d9d2b50-8f4d-4d6e-9d8a-7f1e6b3c2a10")

    /**
     * Active Wi-Fi Network handle from ConnectivityManager.
     * Binding sockets here prevents Android from routing local 192.168.x.x traffic
     * over cellular data when Wi-Fi has no internet or is a hotspot.
     */
    @Volatile
    var wifiNetwork: Network? = null

    fun bindToWifi(sock: Socket) {
        val net = wifiNetwork ?: return
        runCatching { net.bindSocket(sock) }
    }

    fun bindToWifi(sock: DatagramSocket) {
        val net = wifiNetwork ?: return
        runCatching { net.bindSocket(sock) }
    }

    fun buildHeader(
        bits: Int,
        channels: Int,
        flags: Byte,
        sampleRate: Int,
        seq: Int,
        payloadLen: Int
    ): ByteArray {
        val buf = ByteBuffer.allocate(HEADER_SIZE).order(ByteOrder.LITTLE_ENDIAN)
        buf.putInt(MAGIC)
        buf.put(VERSION)
        buf.put(bits.toByte())
        buf.put(channels.toByte())
        buf.put(flags)
        buf.putInt(sampleRate)
        buf.putInt(seq)
        buf.putInt(payloadLen)
        return buf.array()
    }
}

data class ReceiverDevice(
    val name: String,
    val ip: String,
    val tcpPort: Int,
    var viaBluetooth: Boolean = false,
    var viaWifi: Boolean = false,
    var wifiVerified: Boolean = false,
    var btAddress: String? = null,
    var lastSeenMs: Long = System.currentTimeMillis()
) {
    val badge: String
        get() = when {
            viaBluetooth && wifiVerified -> "BT → Wi-Fi"
            wifiVerified -> "Wi-Fi Live"
            viaBluetooth -> "BT (Connecting…)"
            else -> "Wi-Fi"
        }
}
