package com.airwave.sender

import android.Manifest
import android.app.Activity
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.graphics.Color
import android.media.projection.MediaProjectionManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.OpenableColumns
import android.view.View
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat

class MainActivity : AppCompatActivity() {

    private lateinit var statusText: TextView
    private lateinit var selectedTargetText: TextView
    private lateinit var detailText: TextView
    private lateinit var pickFilesBtn: Button
    private lateinit var chimeBtn: Button
    private lateinit var prevBtn: Button
    private lateinit var playPauseBtn: Button
    private lateinit var nextBtn: Button
    private lateinit var stopBtn: Button
    private lateinit var scanBtn: Button
    private lateinit var queueContainer: LinearLayout
    private lateinit var emptyQueueText: TextView
    private lateinit var deviceContainer: LinearLayout
    private lateinit var emptyDevicesText: TextView
    private lateinit var manualIpEdit: EditText
    private lateinit var useManualBtn: Button

    private lateinit var discovery: DiscoveryManager
    private var selectedDevice: ReceiverDevice? = null
    private var lastDevices: List<ReceiverDevice> = emptyList()
    private val queueUris = ArrayList<Uri>()
    private var currentTrackName: String = ""
    private var autoPlayPending: Boolean = false
    private var autoCaptureTriggered: Boolean = false
    private var captureDismissedByUser: Boolean = false

    private val permLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) {
        discovery.scanBluetoothNow()
        maybeAutoStartSystemAudio()
    }

    private val projectionLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { res ->
        val target = selectedDevice
        if (res.resultCode == Activity.RESULT_OK && res.data != null && target != null) {
            captureDismissedByUser = false
            val svc = Intent(this, StreamService::class.java).apply {
                action = StreamService.ACTION_START_SYSTEM_AUDIO
                putExtra(StreamService.EXTRA_IP, target.ip)
                putExtra(StreamService.EXTRA_PORT, target.tcpPort)
                putExtra(StreamService.EXTRA_NAME, target.name)
                putExtra(StreamService.EXTRA_RESULT_CODE, res.resultCode)
                putExtra(StreamService.EXTRA_RESULT_DATA, res.data)
            }
            ContextCompat.startForegroundService(this, svc)
        } else {
            captureDismissedByUser = true
            detailText.text = "Tap Play to start streaming phone audio over Wi-Fi"
        }
    }

    private val filePickerLauncher = registerForActivityResult(
        ActivityResultContracts.OpenMultipleDocuments()
    ) { uris ->
        if (uris.isNullOrEmpty()) return@registerForActivityResult
        for (uri in uris) {
            runCatching {
                contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
            }
            if (!queueUris.contains(uri)) queueUris.add(uri)
        }
        renderQueue()
        if (selectedDevice?.wifiVerified == true && !StreamService.isStreaming) {
            autoPlayPending = false
            playQueueFrom(0)
        } else {
            autoPlayPending = true
            Toast.makeText(this, "Added ${uris.size} track(s). Will play automatically once Wi-Fi connects.", Toast.LENGTH_SHORT).show()
        }
    }

    private val stateReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            val st = intent?.getStringExtra(StreamService.EXTRA_STATUS) ?: return
            val detail = intent.getStringExtra(StreamService.EXTRA_DETAIL) ?: ""
            val track = intent.getStringExtra(StreamService.EXTRA_TRACK) ?: ""
            if (track.isNotBlank()) currentTrackName = track
            updateUiStatus(st, detail)
            renderQueue()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        statusText = findViewById(R.id.statusText)
        selectedTargetText = findViewById(R.id.selectedTargetText)
        detailText = findViewById(R.id.detailText)
        pickFilesBtn = findViewById(R.id.pickFilesBtn)
        chimeBtn = findViewById(R.id.chimeBtn)
        prevBtn = findViewById(R.id.prevBtn)
        playPauseBtn = findViewById(R.id.playPauseBtn)
        nextBtn = findViewById(R.id.nextBtn)
        stopBtn = findViewById(R.id.stopBtn)
        scanBtn = findViewById(R.id.scanBtn)
        queueContainer = findViewById(R.id.queueContainer)
        emptyQueueText = findViewById(R.id.emptyQueueText)
        deviceContainer = findViewById(R.id.deviceContainer)
        emptyDevicesText = findViewById(R.id.emptyDevicesText)
        manualIpEdit = findViewById(R.id.manualIpEdit)
        useManualBtn = findViewById(R.id.useManualBtn)

        discovery = DiscoveryManager(
            this,
            onUpdate = { list ->
                lastDevices = list
                val best = list.firstOrNull { it.wifiVerified } ?: list.firstOrNull()
                if (best != null && (selectedDevice == null || (!selectedDevice!!.wifiVerified && best.wifiVerified) || (selectedDevice!!.ip == best.ip && selectedDevice!!.tcpPort == best.tcpPort))) {
                    val becameVerified = selectedDevice?.wifiVerified != true && best.wifiVerified
                    selectedDevice = best
                    if (!StreamService.isStreaming) {
                        selectedTargetText.text = best.name
                        if (becameVerified) {
                            detailText.text = "${best.badge}  ·  ${best.ip}:${best.tcpPort}  ·  Audio Wi-Fi only (no BT audio)"
                            statusText.text = "WI-FI CONNECTED · AUDIO WI-FI ONLY"
                            statusText.setTextColor(Color.parseColor("#6EE7B7"))
                        }
                    }
                    // Auto-start playback ONLY when user queued/shared files while waiting for Wi-Fi
                    if (best.wifiVerified && autoPlayPending && queueUris.isNotEmpty() && !StreamService.isStreaming) {
                        autoPlayPending = false
                        playQueueFrom(0)
                    } else if (best.wifiVerified && !StreamService.isStreaming && queueUris.isEmpty()) {
                        // Automatically trigger system audio capture prompt once connected over Wi-Fi
                        maybeAutoStartSystemAudio()
                    }
                }
                renderDevices(list)
            },
            onStatus = { msg ->
                if (!StreamService.isStreaming) {
                    detailText.text = msg
                    when {
                        msg.startsWith("Connected over Wi-Fi") -> {
                            statusText.text = "WI-FI CONNECTED · AUDIO WI-FI ONLY"
                            statusText.setTextColor(Color.parseColor("#6EE7B7"))
                        }
                        msg.startsWith("Wi-Fi failed") -> {
                            statusText.text = "BT FOUND · WI-FI UNREACHABLE"
                            statusText.setTextColor(Color.parseColor("#F59E0B"))
                        }
                        msg.startsWith("Found ") -> {
                            statusText.text = "BT DISCOVERED → CONNECTING WI-FI…"
                            statusText.setTextColor(Color.parseColor("#38BDF8"))
                        }
                    }
                }
            }
        )

        pickFilesBtn.setOnClickListener {
            filePickerLauncher.launch(arrayOf("audio/*"))
        }

        prevBtn.setOnClickListener { sendServiceAction(StreamService.ACTION_PREV) }
        nextBtn.setOnClickListener { sendServiceAction(StreamService.ACTION_NEXT) }
        stopBtn.setOnClickListener {
            autoPlayPending = false
            captureDismissedByUser = true
            sendServiceAction(StreamService.ACTION_STOP)
            updateUiStatus("IDLE", "Stream stopped")
        }
        playPauseBtn.setOnClickListener {
            if (StreamService.isStreaming) {
                sendServiceAction(StreamService.ACTION_TOGGLE_PAUSE)
            } else if (queueUris.isNotEmpty()) {
                playQueueFrom(0)
            } else if (selectedDevice?.wifiVerified == true) {
                captureDismissedByUser = false
                autoCaptureTriggered = false
                maybeAutoStartSystemAudio(force = true)
            } else {
                filePickerLauncher.launch(arrayOf("audio/*"))
            }
        }

        scanBtn.setOnClickListener {
            discovery.scanBluetoothNow()
            Toast.makeText(this, "Discovering via Bluetooth → Wi-Fi…", Toast.LENGTH_SHORT).show()
        }

        useManualBtn.setOnClickListener {
            val ip = manualIpEdit.text.toString().trim()
            if (ip.isBlank()) return@setOnClickListener
            selectDevice(ReceiverDevice("Laptop ($ip)", ip, Protocol.TCP_AUDIO_PORT, viaWifi = true))
        }

        chimeBtn.setOnClickListener {
            val target = selectedDevice
            if (target == null) {
                Toast.makeText(this, "Select a discovered speaker first", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            detailText.text = "Sending lossless test chime to ${target.name}…"
            StreamService.sendTestChime(target.ip, target.tcpPort) { _, msg ->
                runOnUiThread {
                    detailText.text = msg
                    Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
                }
            }
        }

        handleShareIntent(intent)
        requestNeededPermissions()
        renderQueue()
        discovery.start()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        handleShareIntent(intent)
    }

    private fun handleShareIntent(intent: Intent?) {
        if (intent == null) return
        val added = ArrayList<Uri>()
        when (intent.action) {
            Intent.ACTION_SEND -> {
                val uri: Uri? = if (Build.VERSION.SDK_INT >= 33) {
                    intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java)
                } else {
                    @Suppress("DEPRECATION")
                    intent.getParcelableExtra(Intent.EXTRA_STREAM)
                }
                if (uri != null) added.add(uri)
            }
            Intent.ACTION_SEND_MULTIPLE -> {
                val list: ArrayList<Uri>? = if (Build.VERSION.SDK_INT >= 33) {
                    intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri::class.java)
                } else {
                    @Suppress("DEPRECATION")
                    intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM)
                }
                if (list != null) added.addAll(list)
            }
        }
        if (added.isNotEmpty()) {
            for (u in added) {
                if (!queueUris.contains(u)) queueUris.add(u)
            }
            renderQueue()
            if (selectedDevice?.wifiVerified == true) {
                autoPlayPending = false
                playQueueFrom(queueUris.indexOf(added[0]).coerceAtLeast(0))
            } else {
                autoPlayPending = true
                detailText.text = "Queued ${added.size} track(s) — will play automatically once Wi-Fi connects"
            }
        }
    }

    private fun playQueueFrom(startIndex: Int) {
        val target = selectedDevice
        if (target == null) {
            Toast.makeText(this, "Wait for laptop discovery or enter IP first", Toast.LENGTH_SHORT).show()
            return
        }
        if (queueUris.isEmpty()) {
            Toast.makeText(this, "Pick audio file(s) first", Toast.LENGTH_SHORT).show()
            return
        }
        val svc = Intent(this, StreamService::class.java).apply {
            action = StreamService.ACTION_PLAY_QUEUE
            putExtra(StreamService.EXTRA_IP, target.ip)
            putExtra(StreamService.EXTRA_PORT, target.tcpPort)
            putExtra(StreamService.EXTRA_NAME, target.name)
            putExtra(StreamService.EXTRA_START_INDEX, startIndex)
            putStringArrayListExtra(StreamService.EXTRA_URIS, ArrayList(queueUris.map { it.toString() }))
        }
        ContextCompat.startForegroundService(this, svc)
    }

    private fun sendServiceAction(action: String) {
        if (!StreamService.isStreaming && action != StreamService.ACTION_STOP) return
        startService(Intent(this, StreamService::class.java).apply { this.action = action })
    }

    private fun requestNeededPermissions() {
        val wanted = mutableListOf<String>()
        wanted.add(Manifest.permission.RECORD_AUDIO)
        if (Build.VERSION.SDK_INT >= 31) {
            wanted.add(Manifest.permission.BLUETOOTH_CONNECT)
            wanted.add(Manifest.permission.BLUETOOTH_SCAN)
        }
        if (Build.VERSION.SDK_INT >= 33) {
            wanted.add(Manifest.permission.POST_NOTIFICATIONS)
        }
        val missing = wanted.filter {
            ContextCompat.checkSelfPermission(this, it) != PackageManager.PERMISSION_GRANTED
        }
        if (missing.isNotEmpty()) {
            permLauncher.launch(missing.toTypedArray())
        }
    }

    private fun maybeAutoStartSystemAudio(force: Boolean = false) {
        val target = selectedDevice ?: return
        if (!target.wifiVerified) return
        if (StreamService.isStreaming) return
        if (!force && (autoCaptureTriggered || captureDismissedByUser)) return

        val hasRecordPerm = ContextCompat.checkSelfPermission(
            this,
            Manifest.permission.RECORD_AUDIO
        ) == PackageManager.PERMISSION_GRANTED
        if (!hasRecordPerm) {
            if (force) permLauncher.launch(arrayOf(Manifest.permission.RECORD_AUDIO))
            return
        }

        autoCaptureTriggered = true
        val mpm = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        projectionLauncher.launch(mpm.createScreenCaptureIntent())
    }

    private fun selectDevice(dev: ReceiverDevice) {
        selectedDevice = dev
        selectedTargetText.text = dev.name
        detailText.text = if (dev.wifiVerified) {
            "${dev.badge}  ·  ${dev.ip}:${dev.tcpPort}  ·  Audio Wi-Fi only (no BT audio)"
        } else {
            "${dev.badge}  ·  ${dev.ip}:${dev.tcpPort}  ·  Connecting over Wi-Fi…"
        }
        renderDevices(lastDevices)
    }

    private fun resolveTrackName(uri: Uri): String {
        runCatching {
            contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { c ->
                if (c.moveToFirst()) {
                    val idx = c.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                    if (idx >= 0) {
                        val n = c.getString(idx)
                        if (!n.isNullOrBlank()) return n
                    }
                }
            }
        }
        return uri.lastPathSegment?.substringAfterLast('/') ?: "Audio Track"
    }

    private fun renderQueue() {
        queueContainer.removeAllViews()
        emptyQueueText.visibility = if (queueUris.isEmpty()) View.VISIBLE else View.GONE
        for ((idx, uri) in queueUris.withIndex()) {
            val name = resolveTrackName(uri)
            val isActive = StreamService.isStreaming && name == currentTrackName
            val row = LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                setPadding(24, 22, 24, 22)
                setBackgroundColor(if (isActive) Color.parseColor("#064E3B") else Color.parseColor("#1A2332"))
                val lp = LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.MATCH_PARENT,
                    LinearLayout.LayoutParams.WRAP_CONTENT
                )
                lp.topMargin = 10
                layoutParams = lp
                setOnClickListener { playQueueFrom(idx) }
            }
            row.addView(TextView(this).apply {
                text = if (isActive) "▶  $name" else "${idx + 1}.  $name"
                textSize = 13f
                setTextColor(if (isActive) Color.parseColor("#6EE7B7") else Color.parseColor("#F1F5F9"))
                layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
                maxLines = 1
            })
            queueContainer.addView(row)
        }
    }

    private fun renderDevices(list: List<ReceiverDevice>) {
        deviceContainer.removeAllViews()
        emptyDevicesText.visibility = if (list.isEmpty()) View.VISIBLE else View.GONE
        for (dev in list) {
            val selected = selectedDevice?.ip == dev.ip && selectedDevice?.tcpPort == dev.tcpPort
            val row = LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                setPadding(28, 26, 28, 26)
                setBackgroundColor(if (selected) Color.parseColor("#064E3B") else Color.parseColor("#1A2332"))
                val lp = LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.MATCH_PARENT,
                    LinearLayout.LayoutParams.WRAP_CONTENT
                )
                lp.topMargin = 14
                layoutParams = lp
                setOnClickListener { selectDevice(dev) }
            }

            val left = LinearLayout(this).apply {
                orientation = LinearLayout.VERTICAL
                layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
            }
            left.addView(TextView(this).apply {
                text = dev.name
                textSize = 15f
                setTextColor(Color.parseColor("#F1F5F9"))
                setTypeface(typeface, android.graphics.Typeface.BOLD)
            })
            left.addView(TextView(this).apply {
                text = "${dev.ip}:${dev.tcpPort}"
                textSize = 12f
                setTextColor(Color.parseColor("#94A3B8"))
            })

            val badge = TextView(this).apply {
                text = dev.badge
                textSize = 11f
                setPadding(18, 8, 18, 8)
                setBackgroundColor(if (dev.wifiVerified) Color.parseColor("#064E3B") else Color.parseColor("#0C2D42"))
                setTextColor(if (dev.wifiVerified) Color.parseColor("#6EE7B7") else Color.parseColor("#7DD3FC"))
            }

            row.addView(left)
            row.addView(badge)
            deviceContainer.addView(row)
        }
    }

    private fun updateUiStatus(status: String, detail: String) {
        when (status) {
            "STREAMING" -> {
                statusText.text = "STREAMING LOSSLESS (PHONE SILENT)"
                statusText.setTextColor(Color.parseColor("#6EE7B7"))
                playPauseBtn.text = "Pause"
            }
            "PAUSED" -> {
                statusText.text = "PAUSED"
                statusText.setTextColor(Color.parseColor("#F59E0B"))
                playPauseBtn.text = "Resume"
            }
            "CONNECTING" -> {
                statusText.text = "CONNECTING…"
                statusText.setTextColor(Color.parseColor("#38BDF8"))
                playPauseBtn.text = "Pause"
            }
            "ERROR" -> {
                statusText.text = "ERROR"
                statusText.setTextColor(Color.parseColor("#FDA4AF"))
                playPauseBtn.text = "Play"
            }
            else -> {
                val verified = selectedDevice?.wifiVerified == true
                statusText.text = if (verified) "WI-FI CONNECTED · AUDIO WI-FI ONLY" else "SEARCHING VIA BLUETOOTH…"
                statusText.setTextColor(if (verified) Color.parseColor("#6EE7B7") else Color.parseColor("#38BDF8"))
                playPauseBtn.text = "Play"
            }
        }
        if (detail.isNotBlank()) detailText.text = detail
    }

    override fun onStart() {
        super.onStart()
        val filter = IntentFilter(StreamService.ACTION_STATE)
        if (Build.VERSION.SDK_INT >= 33) {
            registerReceiver(stateReceiver, filter, Context.RECEIVER_NOT_EXPORTED)
        } else {
            registerReceiver(stateReceiver, filter)
        }
    }

    override fun onStop() {
        try { unregisterReceiver(stateReceiver) } catch (_: Exception) {}
        super.onStop()
    }

    override fun onDestroy() {
        discovery.stop()
        super.onDestroy()
    }
}
