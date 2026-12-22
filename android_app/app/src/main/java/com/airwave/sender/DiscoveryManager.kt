package com.airwave.sender

import android.annotation.SuppressLint
import android.bluetooth.BluetoothAdapter
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothManager
import android.content.Context
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import org.json.JSONObject
import java.io.BufferedReader
import java.io.InputStreamReader
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.SocketException
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Discovers Windows AirWave Receiver laptops using BOTH:
 * 1) Bluetooth RFCOMM SPP handshake (reads receiver's Wi-Fi IP + TCP port)
 * 2) Wi-Fi UDP broadcast listener (port 48910)
 * Also broadcasts this phone's presence over Wi-Fi so the laptop shows it too.
 */
class DiscoveryManager(
    private val context: Context,
    private val onUpdate: (List<ReceiverDevice>) -> Unit
) {
    private val running = AtomicBoolean(false)
    private val mainHandler = Handler(Looper.getMainLooper())
    private val devices = ConcurrentHashMap<String, ReceiverDevice>()
    private val executor = Executors.newCachedThreadPool()
    private var udpSocket: DatagramSocket? = null
    private var multicastLock: WifiManager.MulticastLock? = null

    fun start() {
        if (!running.compareAndSet(false, true)) return
        acquireMulticastLock()
        executor.execute { listenWifiBeacons() }
        executor.execute { announcePhonePresence() }
        scanBluetoothNow()
    }

    fun stop() {
        running.set(false)
        try {
            udpSocket?.close()
        } catch (_: Exception) {
        }
        udpSocket = null
        releaseMulticastLock()
    }

    fun scanBluetoothNow() {
        executor.execute { probePairedBluetoothDevices() }
    }

    private fun acquireMulticastLock() {
        try {
            val wm = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
            multicastLock = wm.createMulticastLock("airwave_discovery").apply {
                setReferenceCounted(false)
                acquire()
            }
        } catch (_: Exception) {
        }
    }

    private fun releaseMulticastLock() {
        try {
            multicastLock?.let { if (it.isHeld) it.release() }
        } catch (_: Exception) {
        }
        multicastLock = null
    }

    private fun upsert(
        name: String,
        ip: String,
        port: Int,
        viaBt: Boolean,
        viaWifi: Boolean,
        btAddr: String? = null
    ) {
        val key = "$ip:$port"
        val existing = devices[key]
        if (existing != null) {
            devices[key] = existing.copy(
                name = name.ifBlank { existing.name },
                viaBluetooth = existing.viaBluetooth || viaBt,
                viaWifi = existing.viaWifi || viaWifi,
                btAddress = btAddr ?: existing.btAddress,
                lastSeenMs = System.currentTimeMillis()
            )
        } else {
            devices[key] = ReceiverDevice(
                name = name.ifBlank { "Windows Speaker" },
                ip = ip,
                tcpPort = port,
                viaBluetooth = viaBt,
                viaWifi = viaWifi,
                btAddress = btAddr,
                lastSeenMs = System.currentTimeMillis()
            )
        }
        notifyUi()
    }

    private fun notifyUi() {
        val list = devices.values.sortedWith(
            compareByDescending<ReceiverDevice> { it.viaBluetooth && it.viaWifi }
                .thenBy { it.name.lowercase() }
        )
        mainHandler.post { onUpdate(list) }
    }

    private fun listenWifiBeacons() {
        try {
            val sock = DatagramSocket(null).apply {
                reuseAddress = true
                broadcast = true
                bind(InetSocketAddress(Protocol.UDP_DISCOVERY_PORT))
            }
            udpSocket = sock
            val buf = ByteArray(2048)

            while (running.get()) {
                val pkt = DatagramPacket(buf, buf.size)
                try {
                    sock.receive(pkt)
                } catch (_: SocketException) {
                    break
                }
                val text = String(pkt.data, 0, pkt.length, Charsets.UTF_8)
                try {
                    val obj = JSONObject(text)
                    if (obj.optString("app") != "airwave") continue
                    if (obj.optString("role") != "receiver") continue
                    val name = obj.optString("name", "Windows Speaker")
                    val ip = obj.optString("ip", pkt.address.hostAddress ?: "")
                    val port = obj.optInt("tcp_port", Protocol.TCP_AUDIO_PORT)
                    if (ip.isNotBlank()) {
                        upsert(name = name, ip = ip, port = port, viaBt = false, viaWifi = true)
                    }
                } catch (_: Exception) {
                }
            }
        } catch (_: Exception) {
        }
    }

    private fun announcePhonePresence() {
        val phoneName = "${Build.MANUFACTURER.replaceFirstChar { it.uppercase() }} ${Build.MODEL}"
        val payload = JSONObject().apply {
            put("app", "airwave")
            put("role", "sender")
            put("name", phoneName)
            put("ver", 1)
        }.toString().toByteArray(Charsets.UTF_8)

        var sock: DatagramSocket? = null
        try {
            sock = DatagramSocket().apply { broadcast = true }
            val bcast = InetAddress.getByName("255.255.255.255")
            while (running.get()) {
                try {
                    sock.send(DatagramPacket(payload, payload.size, bcast, Protocol.UDP_DISCOVERY_PORT))
                } catch (_: Exception) {
                }
                Thread.sleep(1500)
            }
        } catch (_: Exception) {
        } finally {
            try { sock?.close() } catch (_: Exception) {}
        }
    }

    @SuppressLint("MissingPermission")
    private fun probePairedBluetoothDevices() {
        val bm = context.getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager
        val adapter: BluetoothAdapter = bm?.adapter ?: return
        if (!adapter.isEnabled) return

        val bonded: Set<BluetoothDevice> = try {
            adapter.bondedDevices ?: emptySet()
        } catch (_: SecurityException) {
            return
        }

        for (dev in bonded) {
            if (!running.get()) return
            executor.execute {
                try {
                    val sock = dev.createRfcommSocketToServiceRecord(Protocol.BT_SERVICE_UUID)
                    sock.use { s ->
                        s.connect()
                        val reader = BufferedReader(InputStreamReader(s.inputStream, Charsets.UTF_8))
                        val line = reader.readLine() ?: return@use
                        val obj = JSONObject(line)
                        if (obj.optString("app") == "airwave" && obj.optString("role") == "receiver") {
                            val name = obj.optString("name", dev.name ?: "Windows Speaker")
                            val ip = obj.optString("ip", "")
                            val port = obj.optInt("tcp_port", Protocol.TCP_AUDIO_PORT)
                            if (ip.isNotBlank()) {
                                upsert(
                                    name = name,
                                    ip = ip,
                                    port = port,
                                    viaBt = true,
                                    viaWifi = false,
                                    btAddr = dev.address
                                )
                            }
                        }
                    }
                } catch (_: Exception) {
                    // Not running AirWave Receiver on this paired BT device — ignore cleanly
                }
            }
        }
    }
}
