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
import android.os.Build
import android.os.Bundle
import android.view.View
import android.widget.ArrayAdapter
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.Spinner
import android.widget.TextView
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat

class MainActivity : AppCompatActivity() {

    private lateinit var statusText: TextView
    private lateinit var selectedTargetText: TextView
    private lateinit var detailText: TextView
    private lateinit var streamBtn: Button
    private lateinit var chimeBtn: Button
    private lateinit var scanBtn: Button
    private lateinit var qualitySpinner: Spinner
    private lateinit var deviceContainer: LinearLayout
    private lateinit var emptyDevicesText: TextView
    private lateinit var manualIpEdit: EditText
    private lateinit var useManualBtn: Button

    private lateinit var discovery: DiscoveryManager
    private var selectedDevice: ReceiverDevice? = null
    private var lastDevices: List<ReceiverDevice> = emptyList()

    private val qualities = listOf(
        Triple("16-bit / 48 kHz Lossless PCM (1.54 Mbps)", 48000, 16),
        Triple("24-bit / 48 kHz Lossless PCM (2.30 Mbps)", 48000, 24),
        Triple("16-bit / 44.1 kHz CD Lossless PCM (1.41 Mbps)", 44100, 16)
    )

    private val permLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) {
        discovery.scanBluetoothNow()
    }

    private val projectionLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { res ->
        val target = selectedDevice
        if (res.resultCode == Activity.RESULT_OK && res.data != null && target != null) {
            val q = qualities[qualitySpinner.selectedItemPosition.coerceIn(0, qualities.lastIndex)]
            val svc = Intent(this, StreamService::class.java).apply {
                action = StreamService.ACTION_START
                putExtra(StreamService.EXTRA_IP, target.ip)
                putExtra(StreamService.EXTRA_PORT, target.tcpPort)
                putExtra(StreamService.EXTRA_NAME, target.name)
                putExtra(StreamService.EXTRA_SAMPLE_RATE, q.second)
                putExtra(StreamService.EXTRA_BITS, q.third)
                putExtra(StreamService.EXTRA_RESULT_CODE, res.resultCode)
                putExtra(StreamService.EXTRA_RESULT_DATA, res.data)
            }
            ContextCompat.startForegroundService(this, svc)
        } else {
            Toast.makeText(this, "Audio capture permission canceled", Toast.LENGTH_SHORT).show()
        }
    }

    private val stateReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            val st = intent?.getStringExtra(StreamService.EXTRA_STATUS) ?: return
            val detail = intent.getStringExtra(StreamService.EXTRA_DETAIL) ?: ""
            updateUiStatus(st, detail)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        statusText = findViewById(R.id.statusText)
        selectedTargetText = findViewById(R.id.selectedTargetText)
        detailText = findViewById(R.id.detailText)
        streamBtn = findViewById(R.id.streamBtn)
        chimeBtn = findViewById(R.id.chimeBtn)
        scanBtn = findViewById(R.id.scanBtn)
        qualitySpinner = findViewById(R.id.qualitySpinner)
        deviceContainer = findViewById(R.id.deviceContainer)
        emptyDevicesText = findViewById(R.id.emptyDevicesText)
        manualIpEdit = findViewById(R.id.manualIpEdit)
        useManualBtn = findViewById(R.id.useManualBtn)

        val adapter = ArrayAdapter(
            this,
            android.R.layout.simple_spinner_dropdown_item,
            qualities.map { it.first }
        )
        qualitySpinner.adapter = adapter

        discovery = DiscoveryManager(this) { list ->
            lastDevices = list
            if (selectedDevice == null && list.isNotEmpty()) {
                selectDevice(list[0])
            }
            renderDevices(list)
        }

        scanBtn.setOnClickListener {
            discovery.scanBluetoothNow()
            Toast.makeText(this, "Scanning Bluetooth & Wi-Fi…", Toast.LENGTH_SHORT).show()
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
            StreamService.sendTestChime(target.ip, target.tcpPort) { ok, msg ->
                runOnUiThread {
                    detailText.text = msg
                    Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
                }
            }
        }

        streamBtn.setOnClickListener {
            if (StreamService.isStreaming) {
                startService(Intent(this, StreamService::class.java).apply { action = StreamService.ACTION_STOP })
                updateUiStatus("IDLE", "Stream stopped")
                return@setOnClickListener
            }
            val target = selectedDevice
            if (target == null) {
                Toast.makeText(this, "Wait for auto-discovery or enter laptop IP", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            if (ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
                requestNeededPermissions()
                Toast.makeText(this, "Allow Audio permission, then tap Start Streaming again", Toast.LENGTH_LONG).show()
                return@setOnClickListener
            }
            val mpm = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
            projectionLauncher.launch(mpm.createScreenCaptureIntent())
        }

        requestNeededPermissions()
        discovery.start()
    }

    private fun requestNeededPermissions() {
        val wanted = mutableListOf(Manifest.permission.RECORD_AUDIO)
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

    private fun selectDevice(dev: ReceiverDevice) {
        selectedDevice = dev
        selectedTargetText.text = dev.name
        detailText.text = "${dev.badge}  ·  ${dev.ip}:${dev.tcpPort}"
        renderDevices(lastDevices)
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
                setBackgroundColor(Color.parseColor("#0C2D42"))
                setTextColor(if (dev.viaBluetooth) Color.parseColor("#6EE7B7") else Color.parseColor("#7DD3FC"))
            }

            row.addView(left)
            row.addView(badge)
            deviceContainer.addView(row)
        }
    }

    private fun updateUiStatus(status: String, detail: String) {
        when (status) {
            "STREAMING" -> {
                statusText.text = "STREAMING LOSSLESS"
                statusText.setTextColor(Color.parseColor("#6EE7B7"))
                streamBtn.text = "Stop Streaming"
                streamBtn.setBackgroundColor(Color.parseColor("#F43F5E"))
                streamBtn.setTextColor(Color.WHITE)
            }
            "CONNECTING" -> {
                statusText.text = "CONNECTING…"
                statusText.setTextColor(Color.parseColor("#38BDF8"))
                streamBtn.text = "Cancel"
            }
            "ERROR" -> {
                statusText.text = "ERROR"
                statusText.setTextColor(Color.parseColor("#FDA4AF"))
                streamBtn.text = "Start Streaming"
                streamBtn.setBackgroundColor(Color.parseColor("#10B981"))
                streamBtn.setTextColor(Color.parseColor("#04150E"))
            }
            else -> {
                statusText.text = "READY"
                statusText.setTextColor(Color.parseColor("#38BDF8"))
                streamBtn.text = "Start Streaming"
                streamBtn.setBackgroundColor(Color.parseColor("#10B981"))
                streamBtn.setTextColor(Color.parseColor("#04150E"))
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
