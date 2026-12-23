package com.airwave.sender

import android.annotation.SuppressLint
import android.app.Activity
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.ServiceInfo
import android.database.ContentObserver
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.MediaCodec
import android.media.MediaExtractor
import android.media.MediaFormat
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.net.Uri
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import android.provider.OpenableColumns
import android.provider.Settings
import androidx.core.app.NotificationCompat
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.BufferedReader
import java.io.ByteArrayOutputStream
import java.io.InputStream
import java.io.InputStreamReader
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import kotlin.math.PI
import kotlin.math.exp
import kotlin.math.roundToInt
import kotlin.math.sin

/**
 * Direct Lossless Wi-Fi Audio Sender Service.
 *
 * ZERO MediaProjection / screen recording dialog.
 * ZERO AudioRecord / microphone indicator.
 * ZERO audio played from the phone speaker.
 *
 * Decodes local audio files (WAV bit-exact passthrough, FLAC, ALAC/M4A, MP3, OGG, AAC)
 * and streams raw 16/24-bit PCM directly over Wi-Fi TCP to AirWave Receiver on Windows.
 */
class StreamService : Service() {

    companion object {
        const val ACTION_PLAY_QUEUE = "com.airwave.sender.PLAY_QUEUE"
        const val ACTION_START_SYSTEM_AUDIO = "com.airwave.sender.START_SYSTEM_AUDIO"
        const val ACTION_TOGGLE_PAUSE = "com.airwave.sender.TOGGLE_PAUSE"
        const val ACTION_NEXT = "com.airwave.sender.NEXT"
        const val ACTION_PREV = "com.airwave.sender.PREV"
        const val ACTION_STOP = "com.airwave.sender.STOP"
        const val ACTION_STATE = "com.airwave.sender.STATE"

        const val EXTRA_IP = "ip"
        const val EXTRA_PORT = "port"
        const val EXTRA_NAME = "name"
        const val EXTRA_URIS = "uris"
        const val EXTRA_START_INDEX = "start_index"
        const val EXTRA_RESULT_CODE = "result_code"
        const val EXTRA_RESULT_DATA = "result_data"

        const val EXTRA_STATUS = "status"
        const val EXTRA_DETAIL = "detail"
        const val EXTRA_TRACK = "track"

        private const val CHANNEL_ID = "airwave_stream_channel"
        private const val NOTIF_ID = 1001

        @Volatile
        var isStreaming: Boolean = false

        @Volatile
        var isPaused: Boolean = false

        @Volatile
        var activeMode: String = "IDLE" // IDLE, SYSTEM, FILE

        fun sendTestChime(ip: String, port: Int, onResult: (Boolean, String) -> Unit) {
            Thread {
                try {
                    Socket().use { sock ->
                        Protocol.bindToWifi(sock)
                        sock.tcpNoDelay = true
                        sock.connect(InetSocketAddress(ip, port), 4000)
                        val out = sock.getOutputStream()
                        val meta = JSONObject().apply {
                            put("name", "${Build.MANUFACTURER} ${Build.MODEL}")
                            put("track", "Lossless Test Chime")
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

                        val chunkSize = 7680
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
    private val paused = AtomicBoolean(false)
    private val skipDir = AtomicInteger(0) // -1 prev, +1 next
    private var socket: Socket? = null
    private var worker: Thread? = null
    private var audioRecord: AudioRecord? = null
    private var mediaProjection: MediaProjection? = null
    private var seq = 1

    private val outLock = Any()
    @Volatile
    private var activeOut: OutputStream? = null
    private val volExecutor = Executors.newSingleThreadExecutor()
    private var volumeReceiver: BroadcastReceiver? = null
    private var volumeObserver: ContentObserver? = null
    @Volatile
    private var lastSentVolPercent: Int = -1
    @Volatile
    private var lastSentMuted: Boolean = false
    @Volatile
    private var suppressVolumeEchoUntilMs: Long = 0L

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
            ACTION_TOGGLE_PAUSE -> {
                val nowPaused = !paused.get()
                paused.set(nowPaused)
                isPaused = nowPaused
                broadcastState(if (nowPaused) "PAUSED" else "STREAMING", if (nowPaused) "Paused (phone silent)" else "Playing directly on Windows speaker")
                return START_NOT_STICKY
            }
            ACTION_NEXT -> {
                skipDir.set(1)
                paused.set(false)
                isPaused = false
                return START_NOT_STICKY
            }
            ACTION_PREV -> {
                skipDir.set(-1)
                paused.set(false)
                isPaused = false
                return START_NOT_STICKY
            }
            ACTION_START_SYSTEM_AUDIO -> {
                val ip = intent.getStringExtra(EXTRA_IP) ?: return START_NOT_STICKY
                val port = intent.getIntExtra(EXTRA_PORT, Protocol.TCP_AUDIO_PORT)
                val name = intent.getStringExtra(EXTRA_NAME) ?: ip
                val resultCode = intent.getIntExtra(EXTRA_RESULT_CODE, Activity.RESULT_CANCELED)
                val resultData: Intent? = if (Build.VERSION.SDK_INT >= 33) {
                    intent.getParcelableExtra(EXTRA_RESULT_DATA, Intent::class.java)
                } else {
                    @Suppress("DEPRECATION")
                    intent.getParcelableExtra(EXTRA_RESULT_DATA)
                }

                if (resultCode != Activity.RESULT_OK || resultData == null) {
                    broadcastState("ERROR", "System audio capture canceled")
                    stopSelf()
                    return START_NOT_STICKY
                }

                // Android 14 requires starting foreground service with mediaProjection type
                // BEFORE calling MediaProjectionManager.getMediaProjection(...)
                startForegroundCompat("Streaming phone audio to $name…", isProjection = true)
                startSystemAudioStream(ip, port, name, resultCode, resultData)
            }
            ACTION_PLAY_QUEUE -> {
                val ip = intent.getStringExtra(EXTRA_IP) ?: return START_NOT_STICKY
                val port = intent.getIntExtra(EXTRA_PORT, Protocol.TCP_AUDIO_PORT)
                val name = intent.getStringExtra(EXTRA_NAME) ?: ip
                val startIdx = intent.getIntExtra(EXTRA_START_INDEX, 0)
                val uriStrings = intent.getStringArrayListExtra(EXTRA_URIS) ?: arrayListOf()
                val uris = uriStrings.mapNotNull { runCatching { Uri.parse(it) }.getOrNull() }

                if (uris.isEmpty()) {
                    broadcastState("ERROR", "No audio files selected")
                    stopSelf()
                    return START_NOT_STICKY
                }

                startForegroundCompat("Connecting to $name…", isProjection = false)
                startQueueStream(ip, port, name, uris, startIdx.coerceIn(0, uris.lastIndex))
            }
        }
        return START_NOT_STICKY
    }

    private fun startForegroundCompat(text: String, isProjection: Boolean) {
        val notif = buildNotification(text)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val type = if (isProjection) {
                ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION
            } else {
                ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK
            }
            startForeground(NOTIF_ID, notif, type)
        } else {
            startForeground(NOTIF_ID, notif)
        }
    }

    @SuppressLint("MissingPermission")
    private fun startSystemAudioStream(
        ip: String,
        port: Int,
        targetName: String,
        resultCode: Int,
        resultData: Intent
    ) {
        stopStream()
        running.set(true)
        paused.set(false)
        isStreaming = true
        isPaused = false
        activeMode = "SYSTEM"
        seq = 1

        val projection: MediaProjection? = try {
            val mpm = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
            mpm.getMediaProjection(resultCode, resultData)
        } catch (e: Exception) {
            broadcastState("ERROR", "Audio capture start failed: ${e.message ?: "unknown error"}")
            stopStream()
            stopSelf()
            return
        }

        if (projection == null) {
            broadcastState("ERROR", "System audio permission unavailable")
            stopStream()
            stopSelf()
            return
        }

        mediaProjection = projection
        projection.registerCallback(object : MediaProjection.Callback() {
            override fun onStop() {
                if (running.get() && activeMode == "SYSTEM") {
                    stopStream()
                    stopSelf()
                }
            }
        }, Handler(Looper.getMainLooper()))

        worker = Thread {
            var recorder: AudioRecord? = null
            try {
                broadcastState("CONNECTING", "Starting Wi-Fi audio stream to $targetName ($ip)…")

                if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
                    broadcastState("ERROR", "System audio capture requires Android 10 or newer")
                    return@Thread
                }

                val config = AudioPlaybackCaptureConfiguration.Builder(projection)
                    .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
                    .addMatchingUsage(AudioAttributes.USAGE_GAME)
                    .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN)
                    .build()

                var sampleRate = 48000
                var initialized: AudioRecord? = null
                for (sr in intArrayOf(48000, 44100)) {
                    val format = AudioFormat.Builder()
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                        .setSampleRate(sr)
                        .setChannelMask(AudioFormat.CHANNEL_IN_STEREO)
                        .build()
                    val minBuf = AudioRecord.getMinBufferSize(
                        sr,
                        AudioFormat.CHANNEL_IN_STEREO,
                        AudioFormat.ENCODING_PCM_16BIT
                    )
                    if (minBuf <= 0) continue
                    val chunkBytes = ((sr * 20) / 1000) * 4
                    val rec = AudioRecord.Builder()
                        .setAudioFormat(format)
                        .setBufferSizeInBytes(maxOf(minBuf * 2, chunkBytes * 4))
                        .setAudioPlaybackCaptureConfig(config)
                        .build()
                    if (rec.state == AudioRecord.STATE_INITIALIZED) {
                        sampleRate = sr
                        initialized = rec
                        break
                    } else {
                        rec.release()
                    }
                }

                if (initialized == null) {
                    broadcastState("ERROR", "Could not initialize Android audio capture")
                    return@Thread
                }
                recorder = initialized
                audioRecord = initialized

                val sock = Socket()
                Protocol.bindToWifi(sock)
                sock.tcpNoDelay = true
                sock.sendBufferSize = 256 * 1024
                sock.connect(InetSocketAddress(ip, port), 5000)
                socket = sock

                val out = sock.getOutputStream()
                val inp = sock.getInputStream()
                val phoneName = "${Build.MANUFACTURER.replaceFirstChar { it.uppercase() }} ${Build.MODEL}"
                val hello = JSONObject().apply {
                    put("name", phoneName)
                    put("track", "Phone System Audio")
                    put("source", "Wi-Fi System Audio")
                }.toString().toByteArray(Charsets.UTF_8)
                writePacket(out, 16, 2, Protocol.FLAG_META, sampleRate, hello, 0, hello.size)

                val reply = readLineFromStream(inp)
                if (reply != null && reply.contains("\"accepted\":false")) {
                    broadcastState("ERROR", "$targetName declined the Wi-Fi connection")
                    return@Thread
                }

                startVolumeSync(out, inp)
                recorder.startRecording()
                updateNotification("Live Wi-Fi audio → $targetName")
                broadcastState(
                    "STREAMING",
                    String.format("LIVE WI-FI → %s  ·  16-bit / %.1f kHz  ·  Volume synced", targetName, sampleRate / 1000.0),
                    "Phone System Audio"
                )

                val chunkBytes = ((sampleRate * 20) / 1000) * 4 // ~20ms stereo 16-bit PCM
                val buf = ByteArray(chunkBytes)
                var lastPingMs = SystemClock.elapsedRealtime()

                while (running.get()) {
                    if (paused.get()) {
                        Thread.sleep(60)
                        val now = SystemClock.elapsedRealtime()
                        if (now - lastPingMs > 3000) {
                            lastPingMs = now
                            writePacket(out, 16, 2, Protocol.FLAG_PING, sampleRate, null, 0, 0)
                        }
                        continue
                    }

                    val n = recorder.read(buf, 0, buf.size)
                    if (n > 0) {
                        val aligned = (n / 4) * 4
                        if (aligned > 0) {
                            writePacket(out, 16, 2, Protocol.FLAG_AUDIO, sampleRate, buf, 0, aligned)
                            lastPingMs = SystemClock.elapsedRealtime()
                        }
                    } else {
                        Thread.sleep(10)
                        val now = SystemClock.elapsedRealtime()
                        if (now - lastPingMs > 3000) {
                            lastPingMs = now
                            writePacket(out, 16, 2, Protocol.FLAG_PING, sampleRate, null, 0, 0)
                        }
                    }
                }
            } catch (e: Exception) {
                if (running.get()) {
                    broadcastState("ERROR", e.message ?: "Wi-Fi audio stream stopped")
                }
            } finally {
                try { recorder?.stop() } catch (_: Exception) {}
                try { recorder?.release() } catch (_: Exception) {}
                audioRecord = null
                stopStream()
                stopSelf()
            }
        }
        worker?.start()
    }

    private fun startQueueStream(ip: String, port: Int, targetName: String, uris: List<Uri>, startIndex: Int) {
        stopStream()
        running.set(true)
        paused.set(false)
        skipDir.set(0)
        isStreaming = true
        isPaused = false
        activeMode = "FILE"
        seq = 1

        worker = Thread {
            try {
                broadcastState("CONNECTING", "Connecting to $targetName ($ip)…")
                val sock = Socket()
                Protocol.bindToWifi(sock)
                sock.tcpNoDelay = true
                sock.sendBufferSize = 256 * 1024
                sock.connect(InetSocketAddress(ip, port), 5000)
                socket = sock

                val out = sock.getOutputStream()
                val inp = sock.getInputStream()
                val phoneName = "${Build.MANUFACTURER.replaceFirstChar { it.uppercase() }} ${Build.MODEL}"
                val firstTitle = resolveDisplayName(uris[startIndex])

                val hello = JSONObject().apply {
                    put("name", phoneName)
                    put("track", firstTitle)
                    put("source", "Direct Lossless Wi-Fi File")
                }.toString().toByteArray(Charsets.UTF_8)
                writePacket(out, 16, 2, Protocol.FLAG_META, 48000, hello, 0, hello.size)

                val reply = readLineFromStream(inp)
                if (reply != null && reply.contains("\"accepted\":false")) {
                    broadcastState("ERROR", "$targetName declined the connection")
                    return@Thread
                }

                startVolumeSync(out, inp)

                var index = startIndex
                while (running.get() && index in uris.indices) {
                    val uri = uris[index]
                    val title = resolveDisplayName(uri)
                    skipDir.set(0)

                    // Send track change metadata
                    val meta = JSONObject().apply {
                        put("name", phoneName)
                        put("track", title)
                    }.toString().toByteArray(Charsets.UTF_8)
                    writePacket(out, 16, 2, Protocol.FLAG_META, 48000, meta, 0, meta.size)

                    updateNotification("Playing on $targetName: $title")
                    broadcastState("STREAMING", "LIVE → $targetName  ·  $title  (${index + 1}/${uris.size})", title)

                    // Try bit-exact WAV passthrough first; otherwise decode via MediaExtractor + MediaCodec
                    val playedAsWav = tryStreamWavDirect(uri, out, targetName, title)
                    if (!playedAsWav && running.get() && skipDir.get() == 0) {
                        streamViaMediaCodec(uri, out, targetName, title)
                    }

                    val skip = skipDir.getAndSet(0)
                    index = when {
                        skip < 0 -> (index - 1).coerceAtLeast(0)
                        skip > 0 -> index + 1
                        else -> index + 1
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

    /**
     * Parses a standard RIFF WAVE header and streams uncompressed 16-bit or 24-bit PCM bit-exactly
     * without going through MediaCodec. Returns true if the file was a supported PCM WAV.
     */
    private fun tryStreamWavDirect(uri: Uri, out: OutputStream, targetName: String, title: String): Boolean {
        val rawIn = contentResolver.openInputStream(uri) ?: return false
        BufferedInputStream(rawIn, 65536).use { inp ->
            val riff = ByteArray(12)
            if (readFully(inp, riff, 12) < 12) return false
            if (String(riff, 0, 4, Charsets.US_ASCII) != "RIFF" || String(riff, 8, 4, Charsets.US_ASCII) != "WAVE") {
                return false
            }

            var audioFormat = 0
            var channels = 0
            var sampleRate = 0
            var bitsPerSample = 0
            var dataRemaining = -1L

            val chunkHdr = ByteArray(8)
            while (readFully(inp, chunkHdr, 8) == 8) {
                val id = String(chunkHdr, 0, 4, Charsets.US_ASCII)
                val size = ByteBuffer.wrap(chunkHdr, 4, 4).order(ByteOrder.LITTLE_ENDIAN).int.toLong() and 0xFFFFFFFFL
                if (id == "fmt ") {
                    if (size < 16L || size > 4096L) return false
                    val fmt = ByteArray(size.toInt())
                    if (readFully(inp, fmt, size.toInt()) < size.toInt()) return false
                    val bb = ByteBuffer.wrap(fmt).order(ByteOrder.LITTLE_ENDIAN)
                    audioFormat = bb.short.toInt() and 0xFFFF
                    channels = bb.short.toInt() and 0xFFFF
                    sampleRate = bb.int
                    bb.int // byteRate
                    bb.short // blockAlign
                    bitsPerSample = bb.short.toInt() and 0xFFFF
                } else if (id == "data") {
                    dataRemaining = size
                    break
                } else {
                    var toSkip = size + (size and 1L)
                    while (toSkip > 0) {
                        val skipped = inp.skip(toSkip)
                        if (skipped <= 0) break
                        toSkip -= skipped
                    }
                }
            }

            // Support uncompressed PCM (format 1), 16 or 24 bit, mono or stereo
            if (audioFormat != 1 || dataRemaining <= 0) return false
            if (bitsPerSample != 16 && bitsPerSample != 24) return false
            if (channels != 1 && channels != 2) return false
            if (sampleRate < 8000 || sampleRate > 192000) return false

            val mbps = (sampleRate * channels * bitsPerSample) / 1_000_000.0
            broadcastState(
                "STREAMING",
                String.format("BIT-EXACT → %s  ·  %d-bit / %.1f kHz  ·  %.2f Mbps", targetName, bitsPerSample, sampleRate / 1000.0, mbps),
                title
            )

            val bytesPerFrame = channels * (bitsPerSample / 8)
            val chunkBytes = ((sampleRate * 40) / 1000) * bytesPerFrame // 40ms
            val buf = ByteArray(chunkBytes)
            val pacer = Pacer(sampleRate.toLong() * bytesPerFrame)

            var left = dataRemaining
            while (running.get() && skipDir.get() == 0 && left > 0) {
                if (!waitWhilePaused(out, pacer)) return true
                val want = minOf(buf.size.toLong(), left).toInt()
                val n = readFully(inp, buf, want)
                if (n <= 0) break
                val aligned = (n / bytesPerFrame) * bytesPerFrame
                if (aligned > 0) {
                    writePacket(out, bitsPerSample, channels, Protocol.FLAG_AUDIO, sampleRate, buf, 0, aligned)
                    pacer.advance(aligned)
                }
                left -= n
            }
            return true
        }
    }

    /**
     * Decodes FLAC, ALAC/M4A, MP3, OGG, AAC, OPUS, etc. directly to uncompressed PCM over Wi-Fi.
     */
    private fun streamViaMediaCodec(uri: Uri, out: OutputStream, targetName: String, title: String) {
        val extractor = MediaExtractor()
        var codec: MediaCodec? = null
        try {
            extractor.setDataSource(this, uri, null)
            var trackIndex = -1
            var format: MediaFormat? = null
            for (i in 0 until extractor.trackCount) {
                val f = extractor.getTrackFormat(i)
                val mime = f.getString(MediaFormat.KEY_MIME) ?: continue
                if (mime.startsWith("audio/")) {
                    trackIndex = i
                    format = f
                    break
                }
            }
            if (trackIndex < 0 || format == null) {
                broadcastState("ERROR", "No audio track found in $title")
                return
            }

            extractor.selectTrack(trackIndex)
            val mime = format.getString(MediaFormat.KEY_MIME) ?: return
            codec = MediaCodec.createDecoderByType(mime)
            codec.configure(format, null, null, 0)
            codec.start()

            var sampleRate = format.getInteger(MediaFormat.KEY_SAMPLE_RATE)
            var channels = format.getInteger(MediaFormat.KEY_CHANNEL_COUNT).coerceIn(1, 2)
            var pcmEncoding = AudioFormat.ENCODING_PCM_16BIT
            var outBits = 16

            var pacer = Pacer(sampleRate.toLong() * channels * (outBits / 8))
            val info = MediaCodec.BufferInfo()
            var inputDone = false
            var outputDone = false
            var reported = false

            while (running.get() && skipDir.get() == 0 && !outputDone) {
                if (!waitWhilePaused(out, pacer)) break

                if (!inputDone) {
                    val inIdx = codec.dequeueInputBuffer(10_000)
                    if (inIdx >= 0) {
                        val inBuf = codec.getInputBuffer(inIdx) ?: continue
                        val sampleSize = extractor.readSampleData(inBuf, 0)
                        if (sampleSize < 0) {
                            codec.queueInputBuffer(inIdx, 0, 0, 0, MediaCodec.BUFFER_FLAG_END_OF_STREAM)
                            inputDone = true
                        } else {
                            codec.queueInputBuffer(inIdx, 0, sampleSize, extractor.sampleTime, 0)
                            extractor.advance()
                        }
                    }
                }

                val outIdx = codec.dequeueOutputBuffer(info, 10_000)
                when {
                    outIdx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> {
                        val of = codec.outputFormat
                        sampleRate = of.getInteger(MediaFormat.KEY_SAMPLE_RATE)
                        channels = of.getInteger(MediaFormat.KEY_CHANNEL_COUNT).coerceIn(1, 2)
                        pcmEncoding = if (Build.VERSION.SDK_INT >= 24 && of.containsKey(MediaFormat.KEY_PCM_ENCODING)) {
                            of.getInteger(MediaFormat.KEY_PCM_ENCODING)
                        } else {
                            AudioFormat.ENCODING_PCM_16BIT
                        }
                        outBits = when {
                            pcmEncoding == AudioFormat.ENCODING_PCM_FLOAT -> 24
                            Build.VERSION.SDK_INT >= 31 && pcmEncoding == AudioFormat.ENCODING_PCM_24BIT_PACKED -> 24
                            else -> 16
                        }
                        pacer = Pacer(sampleRate.toLong() * channels * (outBits / 8))
                        reported = false
                    }
                    outIdx >= 0 -> {
                        val outBuf = codec.getOutputBuffer(outIdx)
                        if (outBuf != null && info.size > 0) {
                            if (!reported) {
                                reported = true
                                val mbps = (sampleRate * channels * outBits) / 1_000_000.0
                                broadcastState(
                                    "STREAMING",
                                    String.format("LOSSLESS → %s  ·  %d-bit / %.1f kHz  ·  %.2f Mbps", targetName, outBits, sampleRate / 1000.0, mbps),
                                    title
                                )
                            }

                            outBuf.position(info.offset)
                            outBuf.limit(info.offset + info.size)

                            val payload: ByteArray
                            if (pcmEncoding == AudioFormat.ENCODING_PCM_FLOAT) {
                                val floatCount = info.size / 4
                                val fbb = outBuf.order(ByteOrder.LITTLE_ENDIAN)
                                val conv = ByteArray(floatCount * 3)
                                var p = 0
                                for (i in 0 until floatCount) {
                                    val clamped = fbb.float.coerceIn(-1.0f, 0.99999988f)
                                    val v = (clamped * 8388607.0f).toInt().coerceIn(-8388608, 8388607)
                                    conv[p++] = (v and 0xFF).toByte()
                                    conv[p++] = ((v shr 8) and 0xFF).toByte()
                                    conv[p++] = ((v shr 16) and 0xFF).toByte()
                                }
                                payload = conv
                            } else {
                                val raw = ByteArray(info.size)
                                outBuf.get(raw)
                                payload = raw
                            }

                            // Slice into ~40ms packets
                            val bytesPerFrame = channels * (outBits / 8)
                            val maxChunk = ((sampleRate * 40) / 1000) * bytesPerFrame
                            var off = 0
                            while (off < payload.size && running.get() && skipDir.get() == 0) {
                                if (!waitWhilePaused(out, pacer)) break
                                val len = minOf(maxChunk, payload.size - off)
                                val aligned = (len / bytesPerFrame) * bytesPerFrame
                                if (aligned > 0) {
                                    writePacket(out, outBits, channels, Protocol.FLAG_AUDIO, sampleRate, payload, off, aligned)
                                    pacer.advance(aligned)
                                }
                                off += len
                            }
                        }
                        codec.releaseOutputBuffer(outIdx, false)
                        if ((info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) {
                            outputDone = true
                        }
                    }
                }
            }
        } finally {
            try { codec?.stop() } catch (_: Exception) {}
            try { codec?.release() } catch (_: Exception) {}
            try { extractor.release() } catch (_: Exception) {}
        }
    }

    private fun waitWhilePaused(out: OutputStream, pacer: Pacer): Boolean {
        if (!paused.get()) return true
        val pauseBegin = SystemClock.elapsedRealtime()
        var lastPing = pauseBegin
        while (paused.get() && running.get() && skipDir.get() == 0) {
            Thread.sleep(60)
            val now = SystemClock.elapsedRealtime()
            if (now - lastPing > 3000) {
                lastPing = now
                try {
                    writePacket(out, 16, 2, Protocol.FLAG_PING, 48000, null, 0, 0)
                } catch (_: Exception) {
                    return false
                }
            }
        }
        pacer.addPausedMs(SystemClock.elapsedRealtime() - pauseBegin)
        return running.get() && skipDir.get() == 0
    }

    private fun readFully(inp: BufferedInputStream, dst: ByteArray, count: Int): Int {
        var total = 0
        while (total < count) {
            val n = inp.read(dst, total, count - total)
            if (n <= 0) break
            total += n
        }
        return total
    }

    private fun resolveDisplayName(uri: Uri): String {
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

    /** Real-time byte pacer with a small lead-in buffer so the receiver never overflows or starves. */
    private class Pacer(private val bytesPerSec: Long) {
        private val startMs = SystemClock.elapsedRealtime()
        private var pausedTotalMs = 0L
        private var sentBytes = 0L

        fun addPausedMs(ms: Long) {
            if (ms > 0L) pausedTotalMs += ms
        }

        fun advance(bytes: Int) {
            if (bytesPerSec <= 0) return
            sentBytes += bytes
            val expectedMs = (sentBytes * 1000L) / bytesPerSec
            val elapsedMs = SystemClock.elapsedRealtime() - startMs - pausedTotalMs
            // Allow ~220ms burst ahead for Wi-Fi jitter & receiver pre-buffer
            val sleepMs = (expectedMs - elapsedMs) - 220L
            if (sleepMs > 5L) {
                try { Thread.sleep(sleepMs) } catch (_: InterruptedException) {}
            }
        }
    }

    private fun writePacket(
        out: OutputStream,
        bits: Int,
        channels: Int,
        flags: Byte,
        sampleRate: Int,
        payload: ByteArray?,
        offset: Int,
        length: Int
    ) {
        synchronized(outLock) {
            out.write(Protocol.buildHeader(bits, channels, flags, sampleRate, seq++, length))
            if (payload != null && length > 0) {
                out.write(payload, offset, length)
            }
            out.flush()
        }
    }

    /**
     * Reads a single UTF-8 line byte-by-byte so we never buffer ahead into the binary AWLP stream.
     */
    private fun readLineFromStream(inp: InputStream): String? {
        val baos = ByteArrayOutputStream(128)
        while (true) {
            val b = inp.read()
            if (b < 0) return if (baos.size() > 0) baos.toString("UTF-8") else null
            if (b == '\n'.code) return baos.toString("UTF-8").trimEnd('\r')
            if (baos.size() < 4096) baos.write(b)
        }
    }

    private fun readExactBytes(inp: InputStream, dst: ByteArray, count: Int): Boolean {
        var total = 0
        while (total < count) {
            val n = inp.read(dst, total, count - total)
            if (n <= 0) return false
            total += n
        }
        return true
    }

    private fun readPhoneMediaVolume(): Pair<Int, Boolean> {
        val am = getSystemService(Context.AUDIO_SERVICE) as AudioManager
        val max = am.getStreamMaxVolume(AudioManager.STREAM_MUSIC).coerceAtLeast(1)
        val cur = am.getStreamVolume(AudioManager.STREAM_MUSIC).coerceIn(0, max)
        val pct = ((cur * 100f) / max).roundToInt().coerceIn(0, 100)
        val muted = (cur == 0) || (Build.VERSION.SDK_INT >= 23 && am.isStreamMute(AudioManager.STREAM_MUSIC))
        return pct to muted
    }

    private fun pushPhoneVolumeToWindows(force: Boolean = false) {
        val out = activeOut ?: return
        if (!running.get()) return
        if (!force && SystemClock.elapsedRealtime() < suppressVolumeEchoUntilMs) return
        val (pct, muted) = readPhoneMediaVolume()
        if (!force && pct == lastSentVolPercent && muted == lastSentMuted) return
        lastSentVolPercent = pct
        lastSentMuted = muted
        volExecutor.execute {
            if (!running.get() || activeOut !== out) return@execute
            runCatching {
                val payload = JSONObject().apply {
                    put("volume", pct)
                    put("muted", muted)
                    put("source", "phone")
                }.toString().toByteArray(Charsets.UTF_8)
                writePacket(out, 16, 2, Protocol.FLAG_VOLUME, 48000, payload, 0, payload.size)
            }
        }
    }

    private fun applyRemoteWindowsVolume(percent: Int, muted: Boolean) {
        val clamped = percent.coerceIn(0, 100)
        val am = getSystemService(Context.AUDIO_SERVICE) as AudioManager
        val max = am.getStreamMaxVolume(AudioManager.STREAM_MUSIC).coerceAtLeast(1)
        val step = if (muted) 0 else ((clamped * max) / 100f).roundToInt().coerceIn(0, max)
        suppressVolumeEchoUntilMs = SystemClock.elapsedRealtime() + 500L
        lastSentVolPercent = clamped
        lastSentMuted = muted
        runCatching {
            am.setStreamVolume(AudioManager.STREAM_MUSIC, step, 0)
        }
    }

    private fun startVolumeSync(out: OutputStream, inp: InputStream) {
        stopVolumeSync()
        activeOut = out
        lastSentVolPercent = -1

        // 1. Hardware volume rocker listener (works everywhere: Spotify, YouTube, background, lock screen)
        val recv = object : BroadcastReceiver() {
            override fun onReceive(context: Context?, intent: Intent?) {
                if (!running.get()) return
                if (intent?.action == "android.media.VOLUME_CHANGED_ACTION") {
                    val stream = intent.getIntExtra("android.media.EXTRA_VOLUME_STREAM_TYPE", -1)
                    if (stream == AudioManager.STREAM_MUSIC) {
                        pushPhoneVolumeToWindows(force = false)
                    }
                }
            }
        }
        volumeReceiver = recv
        val filter = IntentFilter("android.media.VOLUME_CHANGED_ACTION")
        runCatching {
            if (Build.VERSION.SDK_INT >= 33) {
                registerReceiver(recv, filter, Context.RECEIVER_EXPORTED)
            } else {
                registerReceiver(recv, filter)
            }
        }

        // 2. Settings ContentObserver fallback for devices that throttle VOLUME_CHANGED_ACTION
        val obs = object : ContentObserver(Handler(Looper.getMainLooper())) {
            override fun onChange(selfChange: Boolean) {
                if (running.get()) pushPhoneVolumeToWindows(force = false)
            }
        }
        volumeObserver = obs
        runCatching {
            contentResolver.registerContentObserver(Settings.System.CONTENT_URI, true, obs)
        }

        // 3. Send phone's current volume immediately so Windows syncs right away
        pushPhoneVolumeToWindows(force = true)

        // 4. Listen for Windows -> Phone volume updates on the same TCP connection
        val readerThread = Thread {
            val hdr = ByteArray(Protocol.HEADER_SIZE)
            try {
                while (running.get() && activeOut === out) {
                    if (!readExactBytes(inp, hdr, Protocol.HEADER_SIZE)) break
                    val bb = ByteBuffer.wrap(hdr).order(ByteOrder.LITTLE_ENDIAN)
                    val magic = bb.int
                    if (magic != Protocol.MAGIC) break
                    bb.get() // version
                    bb.get() // bits
                    bb.get() // channels
                    val flags = bb.get()
                    bb.int // sampleRate
                    bb.int // seq
                    val payloadLen = bb.int
                    if (payloadLen < 0 || payloadLen > 65536) break
                    val payload = ByteArray(payloadLen)
                    if (payloadLen > 0 && !readExactBytes(inp, payload, payloadLen)) break

                    if (flags == Protocol.FLAG_VOLUME && payloadLen > 0) {
                        runCatching {
                            val obj = JSONObject(String(payload, Charsets.UTF_8))
                            val vol = obj.optInt("volume", lastSentVolPercent.coerceAtLeast(0))
                            val muted = obj.optBoolean("muted", false)
                            applyRemoteWindowsVolume(vol, muted)
                        }
                    }
                }
            } catch (_: Exception) {
            }
        }
        readerThread.isDaemon = true
        readerThread.start()
    }

    private fun stopVolumeSync() {
        activeOut = null
        val recv = volumeReceiver
        volumeReceiver = null
        if (recv != null) runCatching { unregisterReceiver(recv) }
        val obs = volumeObserver
        volumeObserver = null
        if (obs != null) runCatching { contentResolver.unregisterContentObserver(obs) }
    }

    private fun stopStream() {
        val wasRunning = running.getAndSet(false)
        stopVolumeSync()
        paused.set(false)
        isStreaming = false
        isPaused = false
        activeMode = "IDLE"
        val recToStop = audioRecord
        audioRecord = null
        try { recToStop?.stop() } catch (_: Exception) {}
        try { recToStop?.release() } catch (_: Exception) {}
        val projToStop = mediaProjection
        mediaProjection = null
        try { projToStop?.stop() } catch (_: Exception) {}
        val sockToClose = socket
        socket = null
        try { sockToClose?.close() } catch (_: Exception) {}
        if (wasRunning) {
            broadcastState("IDLE", "Stream stopped")
        }
    }

    override fun onDestroy() {
        stopStream()
        volExecutor.shutdownNow()
        super.onDestroy()
    }

    private fun broadcastState(status: String, detail: String, track: String = "") {
        sendBroadcast(Intent(ACTION_STATE).apply {
            setPackage(packageName)
            putExtra(EXTRA_STATUS, status)
            putExtra(EXTRA_DETAIL, detail)
            if (track.isNotBlank()) putExtra(EXTRA_TRACK, track)
        })
    }

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val ch = NotificationChannel(CHANNEL_ID, "AirWave Direct Wi-Fi Audio", NotificationManager.IMPORTANCE_LOW)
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
        val pauseIntent = PendingIntent.getService(
            this,
            1,
            Intent(this, StreamService::class.java).apply { action = ACTION_TOGGLE_PAUSE },
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
        val stopIntent = PendingIntent.getService(
            this,
            2,
            Intent(this, StreamService::class.java).apply { action = ACTION_STOP },
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("AirWave Lossless Wi-Fi Speaker")
            .setContentText(text)
            .setSmallIcon(android.R.drawable.ic_media_play)
            .setContentIntent(openIntent)
            .addAction(android.R.drawable.ic_media_pause, "Pause/Play", pauseIntent)
            .addAction(android.R.drawable.ic_menu_close_clear_cancel, "Stop", stopIntent)
            .setOngoing(true)
            .build()
    }

    private fun updateNotification(text: String) {
        val nm = getSystemService(NotificationManager::class.java)
        nm.notify(NOTIF_ID, buildNotification(text))
    }
}
