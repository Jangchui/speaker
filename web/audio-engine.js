/**
 * Shared WebSocket + SNTP Clock Sync + Lossless PCM Web Audio Engine.
 * Matches the 32-byte little-endian LSPK binary packet format produced by hub.py.
 */
(function (global) {
  "use strict";

  const PACKET_MAGIC = 0x4c53504b; // "LSPK"
  const HEADER_SIZE = 32;
  const FLAG_SYNC_PULSE = 0x01;

  function detectDeviceHint() {
    const ua = navigator.userAgent || "";
    if (/iPhone/i.test(ua)) return "iPhone";
    if (/iPad/i.test(ua)) return "iPad";
    if (/Android/i.test(ua)) return /Mobile/i.test(ua) ? "Android Phone" : "Android Tablet";
    if (/Macintosh|Mac OS X/i.test(ua)) return "Mac";
    if (/Windows/i.test(ua)) return "Windows PC";
    if (/Linux/i.test(ua)) return "Linux";
    return "Web Browser";
  }

  function formatTime(sec) {
    if (!Number.isFinite(sec) || sec < 0) return "0:00";
    const total = Math.floor(sec);
    const m = Math.floor(total / 60);
    const s = total % 60;
    return `${m}:${String(s).padStart(2, "0")}`;
  }

  function median(arr) {
    if (!arr.length) return 0;
    const sorted = arr.slice().sort((a, b) => a - b);
    const mid = Math.floor(sorted.length / 2);
    return sorted.length % 2 === 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
  }

  class AirWaveClient {
    constructor(options) {
      this.role = options.role || "controller"; // "controller" | "speaker"
      this.name = options.name || detectDeviceHint();
      this.onState = options.onState || (() => {});
      this.onPlayback = options.onPlayback || (() => {});
      this.onSpeakers = options.onSpeakers || (() => {});
      this.onSpeakerConfig = options.onSpeakerConfig || (() => {});
      this.onConnection = options.onConnection || (() => {});
      this.onMetrics = options.onMetrics || (() => {});

      this.ws = null;
      this.clientId = null;
      this.connected = false;
      this.reconnectDelay = 500;
      this.state = null;
      this.playback = null;

      // SNTP clock sync state (serverMs ≈ performance.now() + offsetMs)
      this.syncSamples = [];
      this.offsetMs = 0;
      this.rttMs = null;
      this.jitterMs = null;
      this.syncSeq = 0;
      this.syncSynced = false;
      this._syncTimer = null;
      this._metricsTimer = null;

      // Speaker local config
      this.volume = 1.0;
      this.muted = false;
      this.delayMs = 0.0;
      this.channelMode = "stereo"; // stereo | left | right | mono

      // Web Audio state (speaker mode)
      this.audioCtx = null;
      this.audioReady = false;
      this.masterGain = null;
      this.routingInput = null;
      this.splitter = null;
      this.merger = null;
      this.gLL = null;
      this.gLR = null;
      this.gRL = null;
      this.gRR = null;
      this.analyser = null;
      this.analyserData = null;

      this.activeSources = new Set();
      this.currentGeneration = 0;
      this.currentTrackId = null;
      this.streamOriginServerMs = 0;
      this.lastScheduledEndCtx = 0;
      this.lastDriftMs = null;
      this.pendingSyncPulse = null;
      this.packetsReceived = 0;
      this.packetsDropped = 0;
      this.wakeLock = null;
    }

    connect() {
      const proto = location.protocol === "https:" ? "wss:" : "ws:";
      const url = `${proto}//${location.host}/ws`;
      this.ws = new WebSocket(url);
      this.ws.binaryType = "arraybuffer";

      this.ws.addEventListener("open", () => {
        this.connected = true;
        this.reconnectDelay = 500;
        this.onConnection(true);
        this.sendJson({
          type: "hello",
          role: this.role,
          name: this.name,
          device_hint: detectDeviceHint(),
          volume: this.volume,
          delay_ms: this.delayMs,
          channel_mode: this.channelMode,
          output_sample_rate: this.audioCtx ? this.audioCtx.sampleRate : null,
        });
        if (this.role === "speaker" && this.audioReady) {
          this.sendJson({
            type: "speaker_ready",
            ready: true,
            output_sample_rate: this.audioCtx ? this.audioCtx.sampleRate : null,
          });
        }
        this._startClockSync();
        if (this.role === "speaker") {
          this._startMetricsLoop();
        }
      });

      this.ws.addEventListener("message", (ev) => {
        if (typeof ev.data === "string") {
          this._handleText(ev.data);
        } else if (ev.data instanceof ArrayBuffer) {
          this._handleBinary(ev.data);
        }
      });

      this.ws.addEventListener("close", () => {
        this.connected = false;
        this.onConnection(false);
        this._stopTimers();
        this._stopAllSources();
        const wait = this.reconnectDelay;
        this.reconnectDelay = Math.min(5000, this.reconnectDelay * 1.6);
        setTimeout(() => this.connect(), wait);
      });

      this.ws.addEventListener("error", () => {
        try { this.ws.close(); } catch (_) {}
      });
    }

    sendJson(obj) {
      if (this.ws && this.ws.readyState === WebSocket.OPEN) {
        this.ws.send(JSON.stringify(obj));
      }
    }

    _stopTimers() {
      if (this._syncTimer) {
        clearInterval(this._syncTimer);
        this._syncTimer = null;
      }
      if (this._metricsTimer) {
        clearInterval(this._metricsTimer);
        this._metricsTimer = null;
      }
    }

    _startClockSync() {
      this._stopTimers();
      this.syncSamples = [];
      // Fast initial burst of 8 probes to lock onto lowest-RTT Wi-Fi path quickly
      for (let i = 0; i < 8; i++) {
        setTimeout(() => this._sendSyncProbe(), i * 70);
      }
      this._syncTimer = setInterval(() => this._sendSyncProbe(), 2000);
    }

    _sendSyncProbe() {
      if (!this.connected) return;
      this.syncSeq += 1;
      this.sendJson({
        type: "sync",
        id: this.syncSeq,
        t0: performance.now(),
      });
    }

    _handleSyncAck(msg) {
      const t3 = performance.now();
      const t0 = Number(msg.t0);
      const t1 = Number(msg.t1);
      const t2 = Number(msg.t2);
      if (!Number.isFinite(t0) || !Number.isFinite(t1) || !Number.isFinite(t2)) return;

      const rtt = Math.max(0, (t3 - t0) - (t2 - t1));
      const offset = ((t1 - t0) + (t2 - t3)) / 2;

      this.syncSamples.push({ rtt, offset });
      if (this.syncSamples.length > 16) {
        this.syncSamples.shift();
      }

      // Filter outliers by keeping lowest-RTT 35% (at least 3 when available)
      const sorted = this.syncSamples.slice().sort((a, b) => a.rtt - b.rtt);
      const keepCount = Math.min(sorted.length, Math.max(3, Math.ceil(sorted.length * 0.35)));
      const best = sorted.slice(0, keepCount);

      const newOffset = median(best.map((s) => s.offset));
      const bestRtt = median(best.map((s) => s.rtt));

      // Compute jitter as MAD of RTT across window
      const allRtts = this.syncSamples.map((s) => s.rtt);
      const medRtt = median(allRtts);
      const devs = allRtts.map((r) => Math.abs(r - medRtt));
      const jitter = median(devs);

      // Gentle smoothing once locked so scheduled timestamps don't hop around
      if (!this.syncSynced || Math.abs(newOffset - this.offsetMs) > 25) {
        this.offsetMs = newOffset;
      } else {
        this.offsetMs = this.offsetMs * 0.72 + newOffset * 0.28;
      }
      this.rttMs = bestRtt;
      this.jitterMs = jitter;
      this.syncSynced = true;
    }

    nowServerMs() {
      return performance.now() + this.offsetMs;
    }

    currentPlayheadSec() {
      const pb = this.playback;
      if (!pb) return 0;
      if (pb.status === "playing") {
        const raw = (this.nowServerMs() - pb.stream_origin_server_ms) / 1000;
        const dur = pb.track && pb.track.duration ? pb.track.duration : Infinity;
        return Math.max(0, Math.min(dur, raw));
      }
      return pb.position_sec || 0;
    }

    _handleText(raw) {
      let msg;
      try {
        msg = JSON.parse(raw);
      } catch (_) {
        return;
      }

      if (msg.type === "sync_ack") {
        this._handleSyncAck(msg);
        return;
      }

      if (msg.type === "welcome") {
        this.clientId = msg.client_id;
        if (msg.state) {
          this.state = msg.state;
          this._applyPlayback(msg.state.playback);
          this.onState(msg.state);
        }
        return;
      }

      if (msg.type === "state") {
        this.state = msg.state;
        this._applyPlayback(msg.state.playback);
        this.onState(msg.state);
        return;
      }

      if (msg.type === "playback") {
        if (this.state) this.state.playback = msg.playback;
        this._applyPlayback(msg.playback);
        this.onPlayback(msg.playback);
        return;
      }

      if (msg.type === "speakers") {
        if (this.state) this.state.speakers = msg.speakers;
        this.onSpeakers(msg.speakers);
        return;
      }

      if (msg.type === "speaker_config") {
        const cfg = msg.config || {};
        if (typeof cfg.volume === "number") this.volume = cfg.volume;
        if (typeof cfg.muted === "boolean") this.muted = cfg.muted;
        if (typeof cfg.delay_ms === "number") this.delayMs = cfg.delay_ms;
        if (cfg.channel_mode) this.channelMode = cfg.channel_mode;
        if (cfg.name) this.name = cfg.name;
        this._applyGainAndRouting();
        this.onSpeakerConfig(cfg);
        return;
      }

      if (msg.type === "sync_pulse_info") {
        this.pendingSyncPulse = {
          pulseId: msg.pulse_id,
          targetServerMs: msg.target_server_ms,
        };
      }
    }

    _applyPlayback(pb) {
      if (!pb) return;
      const prevGen = this.currentGeneration;
      const prevStatus = this.playback ? this.playback.status : "stopped";
      this.playback = pb;
      this.currentGeneration = pb.generation || 0;
      this.currentTrackId = pb.track_id;
      this.streamOriginServerMs = pb.stream_origin_server_ms || 0;

      if (this.role === "speaker") {
        if (pb.status !== "playing" || (prevStatus === "playing" && pb.generation !== prevGen)) {
          this._stopAllSources();
        }
        this._applyGainAndRouting();
      }
    }

    async enableSpeakerAudio() {
      const AudioCtx = window.AudioContext || window.webkitAudioContext;
      if (!AudioCtx) {
        throw new Error("Web Audio API is not supported in this browser.");
      }

      if (!this.audioCtx) {
        const ctx = new AudioCtx({ latencyHint: "playback" });
        this.audioCtx = ctx;

        // Routing matrix: supports exact Stereo, Left-only, Right-only, or Mono mix
        this.routingInput = ctx.createGain();
        this.splitter = ctx.createChannelSplitter(2);
        this.merger = ctx.createChannelMerger(2);

        this.gLL = ctx.createGain();
        this.gLR = ctx.createGain();
        this.gRL = ctx.createGain();
        this.gRR = ctx.createGain();

        this.routingInput.connect(this.splitter);
        this.splitter.connect(this.gLL, 0);
        this.splitter.connect(this.gLR, 0);
        this.splitter.connect(this.gRL, 1);
        this.splitter.connect(this.gRR, 1);

        this.gLL.connect(this.merger, 0, 0);
        this.gRL.connect(this.merger, 0, 0);
        this.gLR.connect(this.merger, 0, 1);
        this.gRR.connect(this.merger, 0, 1);

        this.masterGain = ctx.createGain();
        this.analyser = ctx.createAnalyser();
        this.analyser.fftSize = 256;
        this.analyserData = new Uint8Array(this.analyser.frequencyBinCount);

        this.merger.connect(this.masterGain);
        this.masterGain.connect(this.analyser);
        this.analyser.connect(ctx.destination);
      }

      if (this.audioCtx.state !== "running") {
        await this.audioCtx.resume();
      }

      this.audioReady = true;
      this._applyGainAndRouting();
      this._requestWakeLock();

      // Re-run quick clock sync burst right after audio starts
      for (let i = 0; i < 4; i++) {
        setTimeout(() => this._sendSyncProbe(), i * 60);
      }

      this.sendJson({
        type: "speaker_ready",
        ready: true,
        output_sample_rate: this.audioCtx.sampleRate,
      });
    }

    disableSpeakerAudio() {
      this.audioReady = false;
      this._stopAllSources();
      this._releaseWakeLock();
      this.sendJson({
        type: "speaker_ready",
        ready: false,
      });
    }

    async _requestWakeLock() {
      if (!("wakeLock" in navigator) || !navigator.wakeLock) return;
      try {
        this.wakeLock = await navigator.wakeLock.request("screen");
        this.wakeLock.addEventListener("release", () => {
          this.wakeLock = null;
        });
      } catch (_) {
        // Non-fatal (e.g., plain HTTP LAN origin disables wakeLock on some browsers)
      }
    }

    _releaseWakeLock() {
      if (this.wakeLock) {
        try { this.wakeLock.release(); } catch (_) {}
        this.wakeLock = null;
      }
    }

    _applyGainAndRouting() {
      if (!this.audioCtx || !this.masterGain) return;
      const now = this.audioCtx.currentTime;
      const masterVol = this.playback && typeof this.playback.master_volume === "number"
        ? this.playback.master_volume
        : 1.0;
      const targetGain = this.muted ? 0 : Math.max(0, Math.min(1.5, masterVol * this.volume));
      this.masterGain.gain.setTargetAtTime(targetGain, now, 0.015);

      const mode = this.channelMode || "stereo";
      let ll = 1, lr = 0, rl = 0, rr = 1;
      if (mode === "left") {
        ll = 1; lr = 1; rl = 0; rr = 0;
      } else if (mode === "right") {
        ll = 0; lr = 0; rl = 1; rr = 1;
      } else if (mode === "mono") {
        ll = 0.5; lr = 0.5; rl = 0.5; rr = 0.5;
      }
      this.gLL.gain.setTargetAtTime(ll, now, 0.01);
      this.gLR.gain.setTargetAtTime(lr, now, 0.01);
      this.gRL.gain.setTargetAtTime(rl, now, 0.01);
      this.gRR.gain.setTargetAtTime(rr, now, 0.01);
    }

    _serverMsToCtxTime(targetServerMs) {
      const ctx = this.audioCtx;
      const localTargetPerfMs = targetServerMs - this.offsetMs + this.delayMs;

      if (typeof ctx.getOutputTimestamp === "function") {
        const ts = ctx.getOutputTimestamp();
        if (ts && ts.contextTime > 0 && ts.performanceTime > 0) {
          return ts.contextTime + (localTargetPerfMs - ts.performanceTime) / 1000;
        }
      }
      return ctx.currentTime + (localTargetPerfMs - performance.now()) / 1000;
    }

    _decodePCMToBuffer(arrayBuffer, headerOffset, bits, channels, sampleRate, frameCount) {
      const audioBuffer = this.audioCtx.createBuffer(channels, frameCount, sampleRate);
      const view = new DataView(arrayBuffer, headerOffset);

      const channelData = [];
      for (let c = 0; c < channels; c++) {
        channelData.push(audioBuffer.getChannelData(c));
      }

      if (bits === 16) {
        const inv = 1 / 32768.0;
        let p = 0;
        for (let i = 0; i < frameCount; i++) {
          for (let c = 0; c < channels; c++) {
            channelData[c][i] = view.getInt16(p, true) * inv;
            p += 2;
          }
        }
      } else if (bits === 24) {
        // Exact signed 24-bit little-endian to IEEE 754 float32 (24-bit significand = lossless!)
        const inv = 1 / 8388608.0;
        let p = 0;
        const bytes = new Uint8Array(arrayBuffer, headerOffset);
        for (let i = 0; i < frameCount; i++) {
          for (let c = 0; c < channels; c++) {
            let sample = bytes[p] | (bytes[p + 1] << 8) | (bytes[p + 2] << 16);
            if (sample & 0x800000) sample |= ~0xffffff; // sign extend
            channelData[c][i] = sample * inv;
            p += 3;
          }
        }
      } else {
        throw new Error(`Unsupported PCM bit depth: ${bits}`);
      }

      return audioBuffer;
    }

    _handleBinary(buf) {
      if (this.role !== "speaker" || !this.audioReady || !this.audioCtx) return;
      if (buf.byteLength < HEADER_SIZE) return;

      const hdr = new DataView(buf, 0, HEADER_SIZE);
      const magic = hdr.getUint32(0, true);
      if (magic !== PACKET_MAGIC) return;

      const bits = hdr.getUint8(5);
      const channels = hdr.getUint8(6);
      const flags = hdr.getUint8(7);
      const trackId = hdr.getUint32(8, true);
      const generation = hdr.getUint32(12, true);
      const sampleRate = hdr.getUint32(16, true);
      const frameCount = hdr.getUint32(20, true);
      const startFrame = Number(hdr.getBigUint64(24, true));

      const expectedBytes = HEADER_SIZE + frameCount * channels * (bits / 8);
      if (buf.byteLength < expectedBytes || frameCount <= 0) return;

      // One-shot alignment chime
      if (flags & FLAG_SYNC_PULSE) {
        const audioBuf = this._decodePCMToBuffer(buf, HEADER_SIZE, bits, channels, sampleRate, frameCount);
        let targetMs = this.nowServerMs() + 250;
        if (this.pendingSyncPulse && this.pendingSyncPulse.pulseId === generation) {
          targetMs = this.pendingSyncPulse.targetServerMs;
          this.pendingSyncPulse = null;
        }
        const when = Math.max(this.audioCtx.currentTime + 0.01, this._serverMsToCtxTime(targetMs));
        const src = this.audioCtx.createBufferSource();
        src.buffer = audioBuf;
        src.connect(this.routingInput);
        src.start(when);
        return;
      }

      // Drop stale chunks from prior seek/pause/track
      if (!this.playback || this.playback.status !== "playing" || generation !== this.currentGeneration) {
        this.packetsDropped += 1;
        return;
      }

      this.packetsReceived += 1;

      const audioBuf = this._decodePCMToBuffer(buf, HEADER_SIZE, bits, channels, sampleRate, frameCount);
      const chunkServerMs = this.streamOriginServerMs + (startFrame / sampleRate) * 1000;
      const targetCtx = this._serverMsToCtxTime(chunkServerMs);
      const nowCtx = this.audioCtx.currentTime;
      const durSec = frameCount / sampleRate;

      // Track drift relative to previous scheduled chunk edge
      if (this.lastScheduledEndCtx > nowCtx && Math.abs(targetCtx - this.lastScheduledEndCtx) < 0.25) {
        this.lastDriftMs = (targetCtx - this.lastScheduledEndCtx) * 1000;
      }

      let startAt = targetCtx;
      let offsetSec = 0;

      if (targetCtx < nowCtx) {
        // Chunk arrived late — jump directly into its live offset so we stay dead-on-beat!
        const lateSec = nowCtx - targetCtx + 0.008;
        if (lateSec >= durSec) {
          this.packetsDropped += 1;
          return;
        }
        offsetSec = lateSec;
        startAt = nowCtx + 0.008;
      }

      const src = this.audioCtx.createBufferSource();
      src.buffer = audioBuf;
      src.connect(this.routingInput);
      this.activeSources.add(src);
      src.onended = () => {
        this.activeSources.delete(src);
      };
      src.start(startAt, offsetSec);

      const endCtx = startAt + (durSec - offsetSec);
      if (endCtx > this.lastScheduledEndCtx) {
        this.lastScheduledEndCtx = endCtx;
      }
    }

    _stopAllSources() {
      for (const src of this.activeSources) {
        try { src.stop(); } catch (_) {}
        try { src.disconnect(); } catch (_) {}
      }
      this.activeSources.clear();
      this.lastScheduledEndCtx = 0;
    }

    getLevel() {
      if (!this.analyser || !this.analyserData || !this.audioReady) return 0;
      this.analyser.getByteTimeDomainData(this.analyserData);
      let sum = 0;
      for (let i = 0; i < this.analyserData.length; i++) {
        const v = (this.analyserData[i] - 128) / 128;
        sum += v * v;
      }
      return Math.min(1, Math.sqrt(sum / this.analyserData.length) * 3.2);
    }

    getMetrics() {
      const bufferMs =
        this.audioCtx && this.lastScheduledEndCtx > this.audioCtx.currentTime
          ? (this.lastScheduledEndCtx - this.audioCtx.currentTime) * 1000
          : 0;
      return {
        rtt_ms: this.rttMs,
        offset_ms: this.syncSynced ? this.offsetMs : null,
        jitter_ms: this.jitterMs,
        buffer_ms: Math.max(0, bufferMs),
        drift_ms: this.lastDriftMs,
        output_sample_rate: this.audioCtx ? this.audioCtx.sampleRate : null,
        packets_received: this.packetsReceived,
        packets_dropped: this.packetsDropped,
        audio_ready: this.audioReady,
      };
    }

    _startMetricsLoop() {
      if (this._metricsTimer) clearInterval(this._metricsTimer);
      this._metricsTimer = setInterval(() => {
        const m = this.getMetrics();
        this.onMetrics(m);
        if (this.connected) {
          this.sendJson({
            type: "metrics",
            rtt_ms: m.rtt_ms,
            offset_ms: m.offset_ms,
            jitter_ms: m.jitter_ms,
            buffer_ms: m.buffer_ms,
            drift_ms: m.drift_ms,
            output_sample_rate: m.output_sample_rate,
          });
        }
      }, 1500);
    }

    updateSelf(patch) {
      if (typeof patch.name === "string") this.name = patch.name;
      if (typeof patch.volume === "number") this.volume = patch.volume;
      if (typeof patch.muted === "boolean") this.muted = patch.muted;
      if (typeof patch.delay_ms === "number") this.delayMs = patch.delay_ms;
      if (patch.channel_mode) this.channelMode = patch.channel_mode;
      this._applyGainAndRouting();
      this.sendJson(Object.assign({ type: "update_self" }, patch));
    }
  }

  global.AirWave = {
    AirWaveClient,
    formatTime,
    detectDeviceHint,
  };
})(window);
