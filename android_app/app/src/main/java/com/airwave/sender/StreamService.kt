package com.airwave.sender

import android.annotation.SuppressLint
import android.app.Activity
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import org.json.JSONObject
import java.io.BufferedReader
import java.io.InputStreamReader
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.math.PI
import kotlin.math.exp
import kotlin.math.sin

class StreamService : Service() {

    companion object {
        const val ACTION_START = "com.airwave.sender.START"
        const val ACTION_STOP = "com.airwave.sender.STOP"
        const val ACTION_STATE = "com.airwave.sender.STATE"

        const val EXTRA_IP = "ip"
        const val EXTRA_PORT = "port"
        const val EXTRA_NAME = "name"
        const val EXTRA_SAMPLE_RATE = "sample_rate"
        const val EXTRA_BITS = "bits"
        const val EXTRA_RESULT_CODE = "result_code"
        const val EXTRA_RESULT_DATA = "result_data"

        const val EXTRA_STATUS = "status"
        const val EXTRA_DETAIL = "detail"

        private const val CHANNEL_ID = "airwave_stream_channel"
        private const val NOTIF_ID = 1001

        @Volatile
        var isStreaming: Boolean = false

        fun sendTestChime(ip: String, port: Int, onResult: (Boolean, String) -> Unit) {
            Thread {
                try {
                    Socket().use { sock ->
                        sock.tcpNoDelay = true
                        sock.connect(InetSocketAddress(ip, port), 4000)
                        val out = sock.getOutputStream()
                        val meta = JSONObject().apply {
                            put("name", "${Build.MANUFACTURER} ${Build.MODEL}")
                            put("source", "Test Chime")
                        }.toString().toByteArray(Charsets.UTF_8)
                        out.write(Protocol.buildHeader(16, 2, Protocol.FLAG_META, 48000, 0, meta.size))
                        out.write(meta)
                        out.flush()

                        val reader = BufferedReader(InputStreamReader(sock.getInputStream(), Charsets.UTF_8))
                        val reply = reader.readLine()
                        if (reply != null && reply.contains("\"accepted\":false")) {
                            onResult(false, "Receiver declined connection")
                            return@Thread
                        }

                        // Synthesize a clean 16-bit / 48 kHz lossless stereo chime (0.7s)
                        val sr = 48000
                        val totalFrames = (sr * 0.7).toInt()
                        val pcm = ByteArray(totalFrames * 4)
                        val freqs = doubleArrayOf(523.25, 659.25, 783.99, 1046.50)
                        var p = 0
                        for (i in 0 until totalFrames) {
                            val t = i.toDouble() / sr
                            var sig = 0.0
                            for ((idx, fq) in freqs.withIndex()) {
                                val dt = t - idx * 0.08
                                if (dt >= 0.0) {
                                    sig += sin(2.0 * PI * fq * dt) * exp(-dt * 5.0) * 0.22
                                }
                            }
                            val s = (sig.coerceIn(-1.0, 1.0) * 32767.0).toInt()
                            val lo = (s and 0xFF).toByte()
                            val hi = ((s shr 8) and 0xFF).toByte()
                            pcm[p++] = lo; pcm[p++] = hi
                            pcm[p++] = lo; pcm[p++] = hi
                        }

                        val chunkSize = 7680 // 40ms @ 48kHz 16-bit stereo
                        var off = 0
                        var seq = 1
                        while (off < pcm.size) {
                            val len = minOf(chunkSize, pcm.size - off)
                            out.write(Protocol.buildHeader(16, 2, Protocol.FLAG_AUDIO, sr, seq++, len))
                            out.write(pcm, off, len)
                            out.flush()
                            off += len
                            Thread.sleep(32)
                        }
                        onResult(true, "Test chime played on speaker!")
                    }
                } catch (e: Exception) {
                    onResult(false, e.message ?: "Connection failed")
                }
            }.start()
        }
    }

    private val running = AtomicBoolean(false)
    private var mediaProjection: MediaProjection? = null
    private var audioRecord: AudioRecord? = null
    private var socket: Socket? = null
    private var worker: Thread? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        createNotificationChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                stopStream()
                stopSelf()
                return START_NOT_STICKY
            }
            ACTION_START -> {
                val ip = intent.getStringExtra(EXTRA_IP) ?: return START_NOT_STICKY
                val port = intent.getIntExtra(EXTRA_PORT, Protocol.TCP_AUDIO_PORT)
                val name = intent.getStringExtra(EXTRA_NAME) ?: ip
                val sampleRate = intent.getIntExtra(EXTRA_SAMPLE_RATE, 48000)
                val bits = intent.getIntExtra(EXTRA_BITS, 16)
                val resCode = intent.getIntExtra(EXTRA_RESULT_CODE, Activity.RESULT_CANCELED)
                val resData: Intent? = if (Build.VERSION.SDK_INT >= 33) {
                    intent.getParcelableExtra(EXTRA_RESULT_DATA, Intent::class.java)
                } else {
                    @Suppress("DEPRECATION")
                    intent.getParcelableExtra(EXTRA_RESULT_DATA)
                }

                startForeground(NOTIF_ID, buildNotification("Connecting to $name…"))
                if (resCode == Activity.RESULT_OK && resData != null) {
                    startCaptureAndStream(ip, port, name, sampleRate, bits, resCode, resData)
                } else {
                    broadcastState("ERROR", "Screen audio permission denied")
                    stopSelf()
                }
            }
        }
        return START_NOT_STICKY
    }

    @SuppressLint("MissingPermission")
    private fun startCaptureAndStream(
        ip: String,
        port: Int,
        name: String,
        sampleRate: Int,
        bits: Int,
        resCode: Int,
        resData: Intent
    ) {
        stopStream()
        running.set(true)
        isStreaming = true

        worker = Thread {
            try {
                val mpm = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
                val mp = mpm.getMediaProjection(resCode, resData)
                mediaProjection = mp

                val captureCfg = AudioPlaybackCaptureConfiguration.Builder(mp)
                    .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
                    .addMatchingUsage(AudioAttributes.USAGE_GAME)
                    .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN)
                    .build()

                // Prefer 16-bit PCM (widely supported natively by Android AudioRecord) or 24-bit packed on API 31+
                val useFloatTo24 = (bits == 24 && Build.VERSION.SDK_INT >= 29)
                val encoding = if (useFloatTo24) AudioFormat.ENCODING_PCM_FLOAT else AudioFormat.ENCODING_PCM_16BIT
                val bytesPerSample = if (useFloatTo24) 4 else 2
                val outBytesPerSample = if (useFloatTo24) 3 else 2

                val fmt = AudioFormat.Builder()
                    .setEncoding(encoding)
                    .setSampleRate(sampleRate)
                    .setChannelMask(AudioFormat.CHANNEL_IN_STEREO)
                    .build()

                val minBuf = AudioRecord.getMinBufferSize(sampleRate, AudioFormat.CHANNEL_IN_STEREO, encoding)
                val chunkFrames = (sampleRate * 40) / 1000 // 40ms lossless frames
                val chunkReadBytes = chunkFrames * 2 * bytesPerSample
                val bufSize = maxOf(minBuf * 2, chunkReadBytes * 4)

                val rec = AudioRecord.Builder()
                    .setAudioFormat(fmt)
                    .setBufferSizeInBytes(bufSize)
                    .setAudioPlaybackCaptureConfig(captureCfg)
                    .build()
                audioRecord = rec

                broadcastState("CONNECTING", "Opening Wi-Fi lossless link to $name ($ip)…")
                val sock = Socket()
                sock.tcpNoDelay = true
                sock.sendBufferSize = 256 * 1024
                sock.connect(InetSocketAddress(ip, port), 5000)
                socket = sock

                val out: OutputStream = sock.getOutputStream()
                val phoneName = "${Build.MANUFACTURER.replaceFirstChar { it.uppercase() }} ${Build.MODEL}"
                val meta = JSONObject().apply {
                    put("name", phoneName)
                    put("source", "Android System Audio")
                    put("sampleRate", sampleRate)
                    put("bits", if (useFloatTo24) 24 else 16)
                    put("channels", 2)
                }.toString().toByteArray(Charsets.UTF_8)

                out.write(Protocol.buildHeader(if (useFloatTo24) 24 else 16, 2, Protocol.FLAG_META, sampleRate, 0, meta.size))
                out.write(meta)
                out.flush()

                val reader = BufferedReader(InputStreamReader(sock.getInputStream(), Charsets.UTF_8))
                val reply = reader.readLine()
                if (reply != null && reply.contains("\"accepted\":false")) {
                    broadcastState("ERROR", "$name declined the connection")
                    return@Thread
                }

                rec.startRecording()
                val outBits = if (useFloatTo24) 24 else 16
                val mbps = (sampleRate * 2 * outBits) / 1_000_000.0
                updateNotification("Streaming $outBits-bit/${sampleRate / 1000}kHz to $name")
                broadcastState(
                    "STREAMING",
                    String.format("LIVE → %s  ·  %d-bit / %.1f kHz  ·  %.2f Mbps", name, outBits, sampleRate / 1000.0, mbps)
                )

                var seq = 1
                if (useFloatTo24) {
                    val fbuf = FloatArray(chunkFrames * 2)
                    val outPcm = ByteArray(chunkFrames * 2 * 3)
                    while (running.get()) {
                        val read = rec.read(fbuf, 0, fbuf.size, AudioRecord.READ_BLOCKING)
                        if (read <= 0) continue
                        var p = 0
                        for (i in 0 until read) {
                            val clamped = fbuf[i].coerceIn(-1.0f, 0.99999988f)
                            val v = (clamped * 8388607.0f).toInt().coerceIn(-8388608, 8388607)
                            outPcm[p++] = (v and 0xFF).toByte()
                            outPcm[p++] = ((v shr 8) and 0xFF).toByte()
                            outPcm[p++] = ((v shr 16) and 0xFF).toByte()
                        }
                        out.write(Protocol.buildHeader(24, 2, Protocol.FLAG_AUDIO, sampleRate, seq++, p))
                        out.write(outPcm, 0, p)
                    }
                } else {
                    val readBuf = ByteArray(chunkReadBytes)
                    while (running.get()) {
                        val read = rec.read(readBuf, 0, readBuf.size)
                        if (read <= 0) continue
                        val aligned = (read / (2 * outBytesPerSample)) * (2 * outBytesPerSample)
                        if (aligned > 0) {
                            out.write(Protocol.buildHeader(16, 2, Protocol.FLAG_AUDIO, sampleRate, seq++, aligned))
                            out.write(readBuf, 0, aligned)
                        }
                    }
                }
            } catch (e: Exception) {
                if (running.get()) {
                    broadcastState("ERROR", e.message ?: "Stream stopped unexpectedly")
                }
            } finally {
                stopStream()
                stopSelf()
            }
        }
        worker?.start()
    }

    private fun stopStream() {
        val wasRunning = running.getAndSet(false)
        isStreaming = false
        try { audioRecord?.stop() } catch (_: Exception) {}
        try { audioRecord?.release() } catch (_: Exception) {}
        audioRecord = null
        try { mediaProjection?.stop() } catch (_: Exception) {}
        mediaProjection = null
        try { socket?.close() } catch (_: Exception) {}
        socket = null
        if (wasRunning) {
            broadcastState("IDLE", "Stream stopped")
        }
    }

    override fun onDestroy() {
        stopStream()
        super.onDestroy()
    }

    private fun broadcastState(status: String, detail: String) {
        sendBroadcast(Intent(ACTION_STATE).apply {
            setPackage(packageName)
            putExtra(EXTRA_STATUS, status)
            putExtra(EXTRA_DETAIL, detail)
        })
    }

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val ch = NotificationChannel(CHANNEL_ID, "AirWave Lossless Stream", NotificationManager.IMPORTANCE_LOW)
            val nm = getSystemService(NotificationManager::class.java)
            nm.createNotificationChannel(ch)
        }
    }

    private fun buildNotification(text: String): Notification {
        val openIntent = PendingIntent.getActivity(
            this,
            0,
            Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
        val stopIntent = PendingIntent.getService(
            this,
            1,
            Intent(this, StreamService::class.java).apply { action = ACTION_STOP },
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("AirWave Lossless Speaker")
            .setContentText(text)
            .setSmallIcon(android.R.drawable.ic_lock_silent_mode_off)
            .setContentIntent(openIntent)
            .addAction(android.R.drawable.ic_media_pause, "Stop", stopIntent)
            .setOngoing(true)
            .build()
    }

    private fun updateNotification(text: String) {
        val nm = getSystemService(NotificationManager::class.java)
        nm.notify(NOTIF_ID, buildNotification(text))
    }
}
