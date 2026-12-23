package com.airwave.volumesync

import android.annotation.SuppressLint
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.bluetooth.BluetoothAdapter
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothSocket
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.ServiceInfo
import android.database.ContentObserver
import android.media.AudioManager
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import android.provider.Settings
import androidx.core.app.NotificationCompat
import org.json.JSONObject
import java.io.BufferedReader
import java.io.InputStreamReader
import java.io.OutputStream
import java.util.UUID
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.math.roundToInt

/**
 * Tiny Bluetooth RFCOMM volume-sync foreground service.
 * - ZERO audio streaming (all audio uses native Windows Bluetooth A2DP Speaker).
 * - ZERO RECORD_AUDIO / MediaProjection / INTERNET permissions.
 * - Syncs phone hardware volume rocker (STREAM_MUSIC) <-> AirWaveReceiver.exe slider & Windows master volume.
 */
class VolumeSyncService : Service() {

    companion object {
        val SERVICE_UUID: UUID = UUID.fromString("8d9d2b50-8f4d-4d6e-9d8a-7f1e6b3c2a11")

        const val ACTION_START = "com.airwave.volumesync.START"
        const val ACTION_STOP = "com.airwave.volumesync.STOP"
        const val ACTION_STATE = "com.airwave.volumesync.STATE"

        const val EXTRA_CONNECTED = "connected"
        const val EXTRA_PEER = "peer"
        const val EXTRA_VOLUME = "volume"
        const val EXTRA_MUTED = "muted"
        const val EXTRA_DETAIL = "detail"

        private const val CHANNEL_ID = "airwave_volsync_channel"
        private const val NOTIF_ID = 2001

        @Volatile
        var isRunning: Boolean = false
    }

    private val running = AtomicBoolean(false)
    private val connecting = AtomicBoolean(false)
    private val writeLock = Any()
    private val txExecutor = Executors.newSingleThreadExecutor()
    private val scheduler: ScheduledExecutorService = Executors.newSingleThreadScheduledExecutor()

    @Volatile
    private var activeSocket: BluetoothSocket? = null
    @Volatile
    private var activeOut: OutputStream? = null
    @Volatile
    private var connectedPeer: String = ""
    @Volatile
    private var lastSentVol: Int = -1
    @Volatile
    private var lastSentMuted: Boolean = false
    @Volatile
    private var suppressEchoUntilMs: Long = 0L

    private var volumeReceiver: BroadcastReceiver? = null
    private var volumeObserver: ContentObserver? = null
    private var btReceiver: BroadcastReceiver? = null

    private val phoneName: String =
        "${Build.MANUFACTURER.replaceFirstChar { it.uppercase() }} ${Build.MODEL}"

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        createChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) {
            stopSync()
            stopSelf()
            return START_NOT_STICKY
        }

        if (running.compareAndSet(false, true)) {
            isRunning = true
            startForegroundCompat("Searching for AirWave Receiver…")
            registerVolumeWatchers()
            registerBtWatcher()
            broadcastState(false, "", "Searching paired Bluetooth PC…")
            triggerConnect()

            scheduler.scheduleWithFixedDelay({
                if (running.get() && activeSocket == null) {
                    triggerConnect()
                }
            }, 4, 4, TimeUnit.SECONDS)
        }
        return START_STICKY
    }

    private fun startForegroundCompat(text: String) {
        val notif = buildNotification(text)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(NOTIF_ID, notif, ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE)
        } else {
            startForeground(NOTIF_ID, notif)
        }
    }

    private fun registerVolumeWatchers() {
        val vRecv = object : BroadcastReceiver() {
            override fun onReceive(context: Context?, intent: Intent?) {
                if (!running.get()) return
                if (intent?.action == "android.media.VOLUME_CHANGED_ACTION") {
                    val stream = intent.getIntExtra("android.media.EXTRA_VOLUME_STREAM_TYPE", -1)
                    if (stream == AudioManager.STREAM_MUSIC) {
                        sendPhoneVolume(force = false)
                    }
                }
            }
        }
        volumeReceiver = vRecv
        val vFilter = IntentFilter("android.media.VOLUME_CHANGED_ACTION")
        runCatching {
            if (Build.VERSION.SDK_INT >= 33) {
                registerReceiver(vRecv, vFilter, Context.RECEIVER_EXPORTED)
            } else {
                registerReceiver(vRecv, vFilter)
            }
        }

        val obs = object : ContentObserver(Handler(Looper.getMainLooper())) {
            override fun onChange(selfChange: Boolean) {
                if (running.get()) sendPhoneVolume(force = false)
            }
        }
        volumeObserver = obs
        runCatching {
            contentResolver.registerContentObserver(Settings.System.CONTENT_URI, true, obs)
        }
    }

    private fun registerBtWatcher() {
        val bRecv = object : BroadcastReceiver() {
            override fun onReceive(context: Context?, intent: Intent?) {
                if (!running.get()) return
                when (intent?.action) {
                    BluetoothAdapter.ACTION_STATE_CHANGED -> {
                        val st = intent.getIntExtra(BluetoothAdapter.EXTRA_STATE, BluetoothAdapter.ERROR)
                        if (st == BluetoothAdapter.STATE_ON && activeSocket == null) {
                            triggerConnect()
                        }
                    }
                    BluetoothDevice.ACTION_ACL_CONNECTED -> {
                        if (activeSocket == null) triggerConnect()
                    }
                }
            }
        }
        btReceiver = bRecv
        val filter = IntentFilter().apply {
            addAction(BluetoothAdapter.ACTION_STATE_CHANGED)
            addAction(BluetoothDevice.ACTION_ACL_CONNECTED)
        }
        runCatching {
            if (Build.VERSION.SDK_INT >= 33) {
                registerReceiver(bRecv, filter, Context.RECEIVER_EXPORTED)
            } else {
                registerReceiver(bRecv, filter)
            }
        }
    }

    @SuppressLint("MissingPermission")
    private fun triggerConnect() {
        if (!running.get() || activeSocket != null) return
        if (!connecting.compareAndSet(false, true)) return

        txExecutor.execute {
            try {
                val bm = getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager
                val adapter: BluetoothAdapter = bm?.adapter ?: run {
                    broadcastState(false, "", "Bluetooth unavailable")
                    return@execute
                }
                if (!adapter.isEnabled) {
                    broadcastState(false, "", "Turn on Bluetooth to sync volume")
                    return@execute
                }
                val bonded: Set<BluetoothDevice> = try {
                    adapter.bondedDevices ?: emptySet()
                } catch (_: SecurityException) {
                    broadcastState(false, "", "Allow Bluetooth permission")
                    return@execute
                }
                if (bonded.isEmpty()) {
                    broadcastState(false, "", "Pair your Windows PC in Bluetooth Settings")
                    return@execute
                }

                try { adapter.cancelDiscovery() } catch (_: Exception) {}

                for (dev in bonded) {
                    if (!running.get() || activeSocket != null) return@execute
                    val sock = tryOpenAirWaveSocket(dev) ?: continue
                    runConnectedSession(sock, dev.name ?: "Windows PC")
                    return@execute
                }
                broadcastState(false, "", "Open AirWaveReceiver.exe on your Windows PC")
            } finally {
                connecting.set(false)
            }
        }
    }

    @SuppressLint("MissingPermission")
    private fun tryOpenAirWaveSocket(dev: BluetoothDevice): BluetoothSocket? {
        val creators = listOf(
            { dev.createRfcommSocketToServiceRecord(SERVICE_UUID) },
            { dev.createInsecureRfcommSocketToServiceRecord(SERVICE_UUID) }
        )

        for (create in creators) {
            var sock: BluetoothSocket? = null
            var watchdog: java.util.concurrent.ScheduledFuture<*>? = null
            try {
                val s = create()
                sock = s
                watchdog = scheduler.schedule({
                    runCatching { s.close() }
                }, 6, TimeUnit.SECONDS)

                s.connect()
                watchdog.cancel(false)

                val reader = BufferedReader(InputStreamReader(s.inputStream, Charsets.UTF_8))
                val greeting = reader.readLine() ?: continue
                val obj = JSONObject(greeting)
                if (obj.optString("app") == "airwave-vol") {
                    connectedPeer = obj.optString("name", dev.name ?: "Windows PC")
                    return s
                }
                runCatching { s.close() }
            } catch (_: Exception) {
                watchdog?.cancel(false)
                runCatching { sock?.close() }
            }
        }
        return null
    }

    private fun runConnectedSession(sock: BluetoothSocket, fallbackName: String) {
        val peer = connectedPeer.ifBlank { fallbackName }
        activeSocket = sock
        activeOut = sock.outputStream
        lastSentVol = -1

        updateNotification("Synced with $peer")
        broadcastState(true, peer, "Phone volume buttons ↔ AirWave slider synced")
        sendPhoneVolume(force = true)

        try {
            val reader = BufferedReader(InputStreamReader(sock.inputStream, Charsets.UTF_8))
            while (running.get() && activeSocket === sock) {
                val line = reader.readLine() ?: break
                if (line.isBlank()) continue
                runCatching {
                    val obj = JSONObject(line)
                    if (obj.has("volume")) {
                        val vol = obj.optInt("volume", 50).coerceIn(0, 100)
                        val muted = obj.optBoolean("muted", false)
                        applyRemoteVolume(vol, muted, peer)
                    }
                }
            }
        } catch (_: Exception) {
        } finally {
            activeOut = null
            if (activeSocket === sock) activeSocket = null
            runCatching { sock.close() }
            if (running.get()) {
                updateNotification("Reconnecting to AirWave Receiver…")
                broadcastState(false, "", "Disconnected — reconnecting…")
            }
        }
    }

    private fun readPhoneVolume(): Pair<Int, Boolean> {
        val am = getSystemService(Context.AUDIO_SERVICE) as AudioManager
        val max = am.getStreamMaxVolume(AudioManager.STREAM_MUSIC).coerceAtLeast(1)
        val cur = am.getStreamVolume(AudioManager.STREAM_MUSIC).coerceIn(0, max)
        val pct = ((cur * 100f) / max).roundToInt().coerceIn(0, 100)
        val muted = (cur == 0) || (Build.VERSION.SDK_INT >= 23 && am.isStreamMute(AudioManager.STREAM_MUSIC))
        return pct to muted
    }

    private fun sendPhoneVolume(force: Boolean) {
        val (pct, muted) = readPhoneVolume()
        if (!force && SystemClock.elapsedRealtime() < suppressEchoUntilMs) return
        if (!force && pct == lastSentVol && muted == lastSentMuted) return
        lastSentVol = pct
        lastSentMuted = muted

        broadcastState(activeSocket != null, connectedPeer, if (activeSocket != null) "Phone volume buttons ↔ AirWave slider synced" else "Waiting for PC…", pct, muted)

        val out = activeOut ?: return
        txExecutor.execute {
            if (!running.get() || activeOut !== out) return@execute
            runCatching {
                val json = JSONObject().apply {
                    put("app", "airwave-vol")
                    put("name", phoneName)
                    put("volume", pct)
                    put("muted", muted)
                }.toString() + "\n"
                val bytes = json.toByteArray(Charsets.UTF_8)
                synchronized(writeLock) {
                    out.write(bytes)
                    out.flush()
                }
            }
        }
    }

    private fun applyRemoteVolume(percent: Int, muted: Boolean, peer: String) {
        val clamped = percent.coerceIn(0, 100)
        val am = getSystemService(Context.AUDIO_SERVICE) as AudioManager
        val max = am.getStreamMaxVolume(AudioManager.STREAM_MUSIC).coerceAtLeast(1)
        val step = if (muted) 0 else ((clamped * max) / 100f).roundToInt().coerceIn(0, max)
        suppressEchoUntilMs = SystemClock.elapsedRealtime() + 500L
        lastSentVol = clamped
        lastSentMuted = muted
        runCatching {
            am.setStreamVolume(AudioManager.STREAM_MUSIC, step, 0)
        }
        broadcastState(true, peer, "Synced from $peer", clamped, muted)
    }

    private fun stopSync() {
        running.set(false)
        isRunning = false
        scheduler.shutdownNow()
        volumeReceiver?.let { runCatching { unregisterReceiver(it) } }
        volumeReceiver = null
        volumeObserver?.let { runCatching { contentResolver.unregisterContentObserver(it) } }
        volumeObserver = null
        btReceiver?.let { runCatching { unregisterReceiver(it) } }
        btReceiver = null
        activeOut = null
        val s = activeSocket
        activeSocket = null
        runCatching { s?.close() }
        broadcastState(false, "", "Stopped")
    }

    override fun onDestroy() {
        stopSync()
        txExecutor.shutdownNow()
        super.onDestroy()
    }

    private fun broadcastState(
        connected: Boolean,
        peer: String,
        detail: String,
        volOverride: Int? = null,
        mutedOverride: Boolean? = null
    ) {
        val (curVol, curMuted) = readPhoneVolume()
        sendBroadcast(Intent(ACTION_STATE).apply {
            setPackage(packageName)
            putExtra(EXTRA_CONNECTED, connected)
            putExtra(EXTRA_PEER, peer)
            putExtra(EXTRA_VOLUME, volOverride ?: curVol)
            putExtra(EXTRA_MUTED, mutedOverride ?: curMuted)
            putExtra(EXTRA_DETAIL, detail)
        })
    }

    private fun createChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val ch = NotificationChannel(CHANNEL_ID, "AirWave Volume Sync", NotificationManager.IMPORTANCE_LOW)
            val nm = getSystemService(NotificationManager::class.java)
            nm.createNotificationChannel(ch)
        }
    }

    private fun buildNotification(text: String): Notification {
        val openIntent = PendingIntent.getActivity(
            this, 0, Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
        val stopIntent = PendingIntent.getService(
            this, 1, Intent(this, VolumeSyncService::class.java).apply { action = ACTION_STOP },
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("AirWave Volume Sync")
            .setContentText(text)
            .setSmallIcon(android.R.drawable.ic_lock_silent_mode_off)
            .setContentIntent(openIntent)
            .addAction(android.R.drawable.ic_menu_close_clear_cancel, "Stop", stopIntent)
            .setOngoing(true)
            .build()
    }

    private fun updateNotification(text: String) {
        val nm = getSystemService(NotificationManager::class.java)
        nm.notify(NOTIF_ID, buildNotification(text))
    }
}
