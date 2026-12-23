package com.airwave.sender

import android.annotation.SuppressLint
import android.bluetooth.BluetoothAdapter
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothSocket
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import org.json.JSONArray
import org.json.JSONObject
import java.io.BufferedReader
import java.io.InputStreamReader
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.net.SocketException
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Bluetooth-assisted Wi-Fi Discovery & Auto-Connect Manager.
 *
 * Flow (ZERO extra steps once paired):
 *  1. Probes paired Bluetooth devices via RFCOMM SDP to discover the Windows receiver.
 *  2. Exchanges Wi-Fi IP candidates + TCP port over Bluetooth (NO audio ever uses Bluetooth!).
 *  3. Automatically binds to Android's active Wi-Fi Network and verifies/connects over TCP 48911.
 *  4. Automatically retries on Wi-Fi/BT changes and reports exact failure diagnostics back over BT.
 */
class DiscoveryManager(
    private val context: Context,
    private val onUpdate: (List<ReceiverDevice>) -> Unit,
    private val onStatus: (String) -> Unit
) {
    private val running = AtomicBoolean(false)
    private val scanningBt = AtomicBoolean(false)
    private val mainHandler = Handler(Looper.getMainLooper())
    private val devices = ConcurrentHashMap<String, ReceiverDevice>()
    private val executor = Executors.newCachedThreadPool()
    private val scheduler: ScheduledExecutorService = Executors.newSingleThreadScheduledExecutor()

    private var udpSocket: DatagramSocket? = null
    private var multicastLock: WifiManager.MulticastLock? = null
    private var connectivityManager: ConnectivityManager? = null
    private var wifiCallback: ConnectivityManager.NetworkCallback? = null
    private var btReceiverRegistered = false

    private val phoneName: String =
        "${Build.MANUFACTURER.replaceFirstChar { it.uppercase() }} ${Build.MODEL}"

    private val btStateReceiver = object : BroadcastReceiver() {
        override fun onReceive(ctx: Context?, intent: Intent?) {
            if (!running.get()) return
            when (intent?.action) {
                BluetoothAdapter.ACTION_STATE_CHANGED -> {
                    val state = intent.getIntExtra(BluetoothAdapter.EXTRA_STATE, BluetoothAdapter.ERROR)
                    if (state == BluetoothAdapter.STATE_ON) {
                        postStatus("Bluetooth turned ON — scanning for speaker…")
                        scanBluetoothNow()
                    }
                }
                BluetoothDevice.ACTION_ACL_CONNECTED -> {
                    scanBluetoothNow()
                }
            }
        }
    }

    fun start() {
        if (!running.compareAndSet(false, true)) return
        acquireMulticastLock()
        registerWifiMonitor()
        registerBtMonitor()
        executor.execute { listenWifiBeacons() }
        executor.execute { announcePhonePresence() }
        scanBluetoothNow()

        // Automatic retry / keepalive loop so connection recovers with zero taps
        scheduler.scheduleWithFixedDelay({
            if (!running.get()) return@scheduleWithFixedDelay
            val hasVerified = devices.values.any { it.wifiVerified }
            if (!hasVerified) {
                scanBluetoothNow()
            } else {
                // Keepalive probe of the verified Wi-Fi speaker(s)
                for (dev in devices.values.filter { it.wifiVerified }) {
                    executor.execute {
                        val ok = probeWifiEndpoint(dev.ip, dev.tcpPort)
                        if (ok) {
                            upsert(dev.name, dev.ip, dev.tcpPort, dev.viaBluetooth, true, true, dev.btAddress)
                        } else {
                            // Lost Wi-Fi link — clear verified flag and re-discover via BT
                            devices["${dev.ip}:${dev.tcpPort}"] = dev.copy(wifiVerified = false)
                            notifyUi()
                            postStatus("Wi-Fi link lost — reconnecting via Bluetooth…")
                            scanBluetoothNow()
                        }
                    }
                }
            }
        }, 4, 5, TimeUnit.SECONDS)
    }

    fun stop() {
        running.set(false)
        scheduler.shutdownNow()
        try { udpSocket?.close() } catch (_: Exception) {}
        udpSocket = null
        unregisterWifiMonitor()
        unregisterBtMonitor()
        releaseMulticastLock()
        Protocol.wifiNetwork = null
    }

    fun scanBluetoothNow() {
        if (!running.get()) return
        if (!scanningBt.compareAndSet(false, true)) return
        executor.execute {
            try {
                probePairedBluetoothDevices()
            } finally {
                scanningBt.set(false)
            }
        }
    }

    private fun postStatus(msg: String) {
        mainHandler.post { onStatus(msg) }
    }

    private fun registerWifiMonitor() {
        try {
            val cm = context.applicationContext.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
            connectivityManager = cm
            // Seed current Wi-Fi network immediately (even without internet capability!)
            seedCurrentWifiNetwork(cm)

            val req = NetworkRequest.Builder()
                .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
                .build()

            val cb = object : ConnectivityManager.NetworkCallback() {
                override fun onAvailable(network: Network) {
                    Protocol.wifiNetwork = network
                    if (running.get()) {
                        postStatus("Wi-Fi ready — connecting via Bluetooth…")
                        scanBluetoothNow()
                    }
                }

                override fun onLost(network: Network) {
                    if (Protocol.wifiNetwork == network) {
                        Protocol.wifiNetwork = null
                        seedCurrentWifiNetwork(cm)
                    }
                }

                override fun onLinkPropertiesChanged(network: Network, linkProperties: LinkProperties) {
                    Protocol.wifiNetwork = network
                }
            }
            wifiCallback = cb
            cm.registerNetworkCallback(req, cb)
        } catch (_: Exception) {
        }
    }

    @Suppress("DEPRECATION")
    private fun seedCurrentWifiNetwork(cm: ConnectivityManager) {
        runCatching {
            val active = cm.activeNetwork
            if (active != null) {
                val caps = cm.getNetworkCapabilities(active)
                if (caps != null && caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) {
                    Protocol.wifiNetwork = active
                    return
                }
            }
            for (net in cm.allNetworks) {
                val caps = cm.getNetworkCapabilities(net)
                if (caps != null && caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) {
                    Protocol.wifiNetwork = net
                    return
                }
            }
        }
    }

    private fun unregisterWifiMonitor() {
        try {
            val cb = wifiCallback
            if (cb != null) connectivityManager?.unregisterNetworkCallback(cb)
        } catch (_: Exception) {
        }
        wifiCallback = null
    }

    private fun registerBtMonitor() {
        if (btReceiverRegistered) return
        try {
            val filter = IntentFilter().apply {
                addAction(BluetoothAdapter.ACTION_STATE_CHANGED)
                addAction(BluetoothDevice.ACTION_ACL_CONNECTED)
            }
            if (Build.VERSION.SDK_INT >= 33) {
                context.registerReceiver(btStateReceiver, filter, Context.RECEIVER_EXPORTED)
            } else {
                context.registerReceiver(btStateReceiver, filter)
            }
            btReceiverRegistered = true
        } catch (_: Exception) {
        }
    }

    private fun unregisterBtMonitor() {
        if (!btReceiverRegistered) return
        try { context.unregisterReceiver(btStateReceiver) } catch (_: Exception) {}
        btReceiverRegistered = false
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

    private fun getLocalWifiIpv4(): String {
        val cm = connectivityManager ?: return ""
        val net = Protocol.wifiNetwork ?: return ""
        return runCatching {
            val lp = cm.getLinkProperties(net) ?: return ""
            lp.linkAddresses
                .map { it.address }
                .firstOrNull { it is Inet4Address && !it.isLoopbackAddress }
                ?.hostAddress ?: ""
        }.getOrDefault("")
    }

    private fun upsert(
        name: String,
        ip: String,
        port: Int,
        viaBt: Boolean,
        viaWifi: Boolean,
        wifiVerified: Boolean,
        btAddr: String? = null
    ) {
        val key = "$ip:$port"
        // Remove unverified BT placeholder for same PC if a verified IP is now known
        if (wifiVerified && btAddr != null) {
            devices.entries.removeIf { it.key != key && it.value.btAddress == btAddr && !it.value.wifiVerified }
        }
        val existing = devices[key]
        if (existing != null) {
            devices[key] = existing.copy(
                name = name.ifBlank { existing.name },
                viaBluetooth = existing.viaBluetooth || viaBt,
                viaWifi = existing.viaWifi || viaWifi,
                wifiVerified = existing.wifiVerified || wifiVerified,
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
                wifiVerified = wifiVerified,
                btAddress = btAddr,
                lastSeenMs = System.currentTimeMillis()
            )
        }
        notifyUi()
    }

    private fun notifyUi() {
        val list = devices.values.sortedWith(
            compareByDescending<ReceiverDevice> { it.wifiVerified && it.viaBluetooth }
                .thenByDescending { it.wifiVerified }
                .thenByDescending { it.viaBluetooth }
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
            Protocol.bindToWifi(sock)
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
                    val port = obj.optInt("tcp_port", Protocol.TCP_AUDIO_PORT)
                    val candidates = LinkedHashSet<String>()
                    val pktIp = pkt.address?.hostAddress
                    if (!pktIp.isNullOrBlank()) candidates.add(pktIp)
                    val primaryIp = obj.optString("ip", "")
                    if (primaryIp.isNotBlank()) candidates.add(primaryIp)
                    val ipsArr = obj.optJSONArray("ips")
                    if (ipsArr != null) {
                        for (i in 0 until ipsArr.length()) {
                            val s = ipsArr.optString(i, "")
                            if (s.isNotBlank()) candidates.add(s)
                        }
                    }
                    if (candidates.isNotEmpty() && devices.values.none { it.wifiVerified && it.name == name }) {
                        executor.execute {
                            connectOverWifiCandidates(name, candidates.toList(), port, btAddr = null, viaBt = false)
                        }
                    }
                } catch (_: Exception) {
                }
            }
        } catch (_: Exception) {
        }
    }

    private fun announcePhonePresence() {
        val payload = JSONObject().apply {
            put("app", "airwave")
            put("role", "sender")
            put("name", phoneName)
            put("wifi_only", true)
            put("ver", 3)
        }.toString().toByteArray(Charsets.UTF_8)

        var sock: DatagramSocket? = null
        try {
            sock = DatagramSocket().apply { broadcast = true }
            val bcast = InetAddress.getByName("255.255.255.255")
            while (running.get()) {
                try {
                    Protocol.bindToWifi(sock)
                    sock.send(DatagramPacket(payload, payload.size, bcast, Protocol.UDP_DISCOVERY_PORT))
                } catch (_: Exception) {
                }
                Thread.sleep(2000)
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
        if (!adapter.isEnabled) {
            postStatus("Turn on Bluetooth to discover your Windows speaker")
            return
        }

        val bonded: Set<BluetoothDevice> = try {
            adapter.bondedDevices ?: emptySet()
        } catch (_: SecurityException) {
            postStatus("Allow Bluetooth permission to discover your speaker")
            return
        }

        if (bonded.isEmpty()) {
            postStatus("Pair your Windows PC in Bluetooth Settings first")
            return
        }

        try { adapter.cancelDiscovery() } catch (_: Exception) {}

        for (dev in bonded) {
            if (!running.get()) return
            executor.execute {
                val info = fetchWifiInfoOverBluetooth(dev, statusReply = null) ?: return@execute
                val (name, candidates, port) = info
                if (candidates.isEmpty()) {
                    postStatus("Found $name via Bluetooth, but it reported no Wi-Fi IP")
                    return@execute
                }
                // Record BT discovery right away
                upsert(name, candidates[0], port, viaBt = true, viaWifi = false, wifiVerified = false, btAddr = dev.address)
                postStatus("Found $name via Bluetooth — connecting over Wi-Fi…")

                val connectedIp = connectOverWifiCandidates(name, candidates, port, dev.address, viaBt = true)
                if (connectedIp == null) {
                    val myWifi = getLocalWifiIpv4()
                    val reason = if (myWifi.isBlank()) {
                        "Wi-Fi failed — turn on Wi-Fi on your phone"
                    } else {
                        "Wi-Fi failed (phone $myWifi → tried ${candidates.joinToString(", ")}:$port). Same Wi-Fi & Firewall?"
                    }
                    postStatus(reason)
                    // Report failure back to the Windows receiver over Bluetooth so the PC shows it too
                    fetchWifiInfoOverBluetooth(dev, statusReply = reason)
                }
            }
        }
    }

    @SuppressLint("MissingPermission")
    private fun fetchWifiInfoOverBluetooth(
        dev: BluetoothDevice,
        statusReply: String?
    ): Triple<String, List<String>, Int>? {
        val methods = listOf(
            { dev.createRfcommSocketToServiceRecord(Protocol.BT_SERVICE_UUID) },
            { dev.createInsecureRfcommSocketToServiceRecord(Protocol.BT_SERVICE_UUID) }
        )

        for (create in methods) {
            var sock: BluetoothSocket? = null
            var watchdog: java.util.concurrent.ScheduledFuture<*>? = null
            try {
                val s = create()
                sock = s
                // Hard timeout so a non-AirWave BT device never hangs connect()
                watchdog = scheduler.schedule({
                    runCatching { s.close() }
                }, 6, TimeUnit.SECONDS)

                s.connect()
                watchdog.cancel(false)

                val reader = BufferedReader(InputStreamReader(s.inputStream, Charsets.UTF_8))
                val line = reader.readLine() ?: continue
                val obj = JSONObject(line)
                if (obj.optString("app") != "airwave" || obj.optString("role") != "receiver") continue

                val name = obj.optString("name", dev.name ?: "Windows Speaker")
                val port = obj.optInt("tcp_port", Protocol.TCP_AUDIO_PORT)
                val candidates = LinkedHashSet<String>()
                val primaryIp = obj.optString("ip", "")
                if (primaryIp.isNotBlank() && !primaryIp.startsWith("127.")) candidates.add(primaryIp)
                val ipsArr: JSONArray? = obj.optJSONArray("ips")
                if (ipsArr != null) {
                    for (i in 0 until ipsArr.length()) {
                        val ip = ipsArr.optString(i, "")
                        if (ip.isNotBlank() && !ip.startsWith("127.")) candidates.add(ip)
                    }
                }

                // Send our phone name, Wi-Fi IP, and status back to PC over Bluetooth
                runCatching {
                    val reply = JSONObject().apply {
                        put("name", phoneName)
                        put("ip", getLocalWifiIpv4())
                        put(
                            "wifi_status",
                            statusReply ?: "BT discovered — connecting over Wi-Fi…"
                        )
                    }.toString() + "\n"
                    val os = s.outputStream
                    os.write(reply.toByteArray(Charsets.UTF_8))
                    os.flush()
                    Thread.sleep(100)
                }

                return Triple(name, candidates.toList(), port)
            } catch (_: Exception) {
                // Try insecure RFCOMM fallback, or silently skip non-AirWave paired BT devices
            } finally {
                watchdog?.cancel(false)
                runCatching { sock?.close() }
            }
        }
        return null
    }

    private fun connectOverWifiCandidates(
        name: String,
        candidates: List<String>,
        port: Int,
        btAddr: String?,
        viaBt: Boolean
    ): String? {
        for (ip in candidates) {
            if (!running.get()) return null
            if (probeWifiEndpoint(ip, port)) {
                upsert(name, ip, port, viaBt = viaBt, viaWifi = true, wifiVerified = true, btAddr = btAddr)
                postStatus(
                    if (viaBt) "Connected over Wi-Fi ($ip:$port) via Bluetooth"
                    else "Connected over Wi-Fi ($ip:$port)"
                )
                return ip
            }
        }
        return null
    }

    /**
     * Opens a short Wi-Fi TCP connection bound explicitly to Android's Wi-Fi network,
     * sends an AWLP probe metadata packet, and verifies the Windows receiver answers accepted:true.
     */
    private fun probeWifiEndpoint(ip: String, port: Int): Boolean {
        return try {
            Socket().use { sock ->
                Protocol.bindToWifi(sock)
                sock.tcpNoDelay = true
                sock.soTimeout = 3000
                sock.connect(InetSocketAddress(ip, port), 2500)

                val meta = JSONObject().apply {
                    put("name", phoneName)
                    put("probe", true)
                    put("wifi_only", true)
                }.toString().toByteArray(Charsets.UTF_8)

                val out = sock.getOutputStream()
                out.write(Protocol.buildHeader(16, 2, Protocol.FLAG_META, 48000, 0, meta.size))
                out.write(meta)
                out.flush()

                val reader = BufferedReader(InputStreamReader(sock.getInputStream(), Charsets.UTF_8))
                val reply = reader.readLine()
                reply != null && reply.contains("\"accepted\":true")
            }
        } catch (_: Exception) {
            false
        }
    }
}
