package com.airwave.volumesync

import android.Manifest
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.graphics.Color
import android.media.AudioManager
import android.os.Build
import android.os.Bundle
import android.widget.Button
import android.widget.TextView
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import kotlin.math.roundToInt

class MainActivity : AppCompatActivity() {

    private lateinit var statusPill: TextView
    private lateinit var peerText: TextView
    private lateinit var volText: TextView
    private lateinit var detailText: TextView
    private lateinit var toggleBtn: Button

    private val permLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) {
        startSyncIfPermitted()
    }

    private val stateReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            if (intent?.action != VolumeSyncService.ACTION_STATE) return
            val connected = intent.getBooleanExtra(VolumeSyncService.EXTRA_CONNECTED, false)
            val peer = intent.getStringExtra(VolumeSyncService.EXTRA_PEER) ?: ""
            val vol = intent.getIntExtra(VolumeSyncService.EXTRA_VOLUME, -1)
            val muted = intent.getBooleanExtra(VolumeSyncService.EXTRA_MUTED, false)
            val detail = intent.getStringExtra(VolumeSyncService.EXTRA_DETAIL) ?: ""

            if (connected) {
                statusPill.text = "SYNCED"
                statusPill.setTextColor(Color.parseColor("#6EE7B7"))
                peerText.text = peer.ifBlank { "Windows PC" }
            } else if (VolumeSyncService.isRunning) {
                statusPill.text = "SEARCHING…"
                statusPill.setTextColor(Color.parseColor("#38BDF8"))
                peerText.text = "Waiting for AirWaveReceiver.exe…"
            } else {
                statusPill.text = "STOPPED"
                statusPill.setTextColor(Color.parseColor("#94A3B8"))
                peerText.text = "Volume sync stopped"
            }

            if (vol >= 0) {
                volText.text = if (muted) "Volume: Muted ($vol%)" else "Volume: $vol%"
            }
            if (detail.isNotBlank()) detailText.text = detail
            toggleBtn.text = if (VolumeSyncService.isRunning) "Stop Sync" else "Start Sync"
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        statusPill = findViewById(R.id.statusPill)
        peerText = findViewById(R.id.peerText)
        volText = findViewById(R.id.volText)
        detailText = findViewById(R.id.detailText)
        toggleBtn = findViewById(R.id.toggleBtn)

        showCurrentPhoneVolume()

        toggleBtn.setOnClickListener {
            if (VolumeSyncService.isRunning) {
                startService(Intent(this, VolumeSyncService::class.java).apply { action = VolumeSyncService.ACTION_STOP })
                toggleBtn.text = "Start Sync"
            } else {
                requestPermissionsAndStart()
            }
        }

        requestPermissionsAndStart()
    }

    private fun showCurrentPhoneVolume() {
        val am = getSystemService(Context.AUDIO_SERVICE) as AudioManager
        val max = am.getStreamMaxVolume(AudioManager.STREAM_MUSIC).coerceAtLeast(1)
        val cur = am.getStreamVolume(AudioManager.STREAM_MUSIC).coerceIn(0, max)
        val pct = ((cur * 100f) / max).roundToInt().coerceIn(0, 100)
        volText.text = "Volume: $pct%"
    }

    private fun requestPermissionsAndStart() {
        val wanted = mutableListOf<String>()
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
        } else {
            startSyncIfPermitted()
        }
    }

    private fun startSyncIfPermitted() {
        if (Build.VERSION.SDK_INT >= 31) {
            val ok = ContextCompat.checkSelfPermission(
                this,
                Manifest.permission.BLUETOOTH_CONNECT
            ) == PackageManager.PERMISSION_GRANTED
            if (!ok) {
                statusPill.text = "PERMISSION NEEDED"
                statusPill.setTextColor(Color.parseColor("#F59E0B"))
                detailText.text = "Allow Bluetooth permission to sync volume with your Windows PC."
                return
            }
        }
        ContextCompat.startForegroundService(
            this,
            Intent(this, VolumeSyncService::class.java).apply { action = VolumeSyncService.ACTION_START }
        )
        toggleBtn.text = "Stop Sync"
    }

    override fun onStart() {
        super.onStart()
        val filter = IntentFilter(VolumeSyncService.ACTION_STATE)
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
}
