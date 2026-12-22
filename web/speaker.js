(function () {
  "use strict";

  const { AirWaveClient, detectDeviceHint } = window.AirWave;
  const el = (id) => document.getElementById(id);

  const connStatusText = el("connStatusText");
  const syncPill = el("syncPill");
  const losslessBadge = el("losslessBadge");
  const powerBtn = el("powerBtn");
  const powerLabel = el("powerLabel");
  const nowTitle = el("nowTitle");
  const nowSub = el("nowSub");
  const nowFormat = el("nowFormat");
  const levelFill = el("levelFill");
  const nameInput = el("nameInput");
  const volSlider = el("volSlider");
  const volVal = el("volVal");
  const muteBtn = el("muteBtn");
  const delaySlider = el("delaySlider");
  const delayVal = el("delayVal");
  const delayMinusBtn = el("delayMinusBtn");
  const delayPlusBtn = el("delayPlusBtn");
  const chGroup = el("chGroup");
  const diagRtt = el("diagRtt");
  const diagJitter = el("diagJitter");
  const diagBuffer = el("diagBuffer");
  const diagSr = el("diagSr");
  const diagPkts = el("diagPkts");
  const diagOffset = el("diagOffset");
  const toastEl = el("toast");

  let toastTimer = null;
  function showToast(msg) {
    toastEl.textContent = msg;
    toastEl.classList.add("show");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => toastEl.classList.remove("show"), 2400);
  }

  const savedName = localStorage.getItem("airwave_speaker_name") || `${detectDeviceHint()} Speaker`;
  const savedDelay = Number(localStorage.getItem("airwave_speaker_delay") || "0");
  const savedVol = Number(localStorage.getItem("airwave_speaker_vol") || "1");
  const savedCh = localStorage.getItem("airwave_speaker_ch") || "stereo";

  nameInput.value = savedName;
  volSlider.value = String(savedVol);
  volVal.textContent = `${Math.round(savedVol * 100)}%`;
  delaySlider.value = String(savedDelay);
  delayVal.textContent = `${savedDelay > 0 ? "+" : ""}${Math.round(savedDelay)}ms`;

  const client = new AirWaveClient({
    role: "speaker",
    name: savedName,
    onConnection(ok) {
      connStatusText.textContent = ok ? "Connected to Wi-Fi room" : "Reconnecting…";
      if (!ok) {
        syncPill.className = "pill pill-rose";
        syncPill.textContent = "Offline";
      }
    },
    onState(state) {
      renderPlayback(state.playback);
    },
    onPlayback(pb) {
      renderPlayback(pb);
    },
    onSpeakerConfig(cfg) {
      if (typeof cfg.name === "string") {
        nameInput.value = cfg.name;
        localStorage.setItem("airwave_speaker_name", cfg.name);
      }
      if (typeof cfg.volume === "number") {
        volSlider.value = String(cfg.volume);
        volVal.textContent = `${Math.round(cfg.volume * 100)}%`;
        localStorage.setItem("airwave_speaker_vol", String(cfg.volume));
      }
      if (typeof cfg.muted === "boolean") {
        muteBtn.textContent = cfg.muted ? "Unmute" : "Mute";
        muteBtn.classList.toggle("btn-danger", cfg.muted);
      }
      if (typeof cfg.delay_ms === "number") {
        delaySlider.value = String(cfg.delay_ms);
        delayVal.textContent = `${cfg.delay_ms > 0 ? "+" : ""}${Math.round(cfg.delay_ms)}ms`;
        localStorage.setItem("airwave_speaker_delay", String(cfg.delay_ms));
      }
      if (cfg.channel_mode) {
        setChannelUI(cfg.channel_mode);
        localStorage.setItem("airwave_speaker_ch", cfg.channel_mode);
      }
    },
    onMetrics(m) {
      diagRtt.textContent = m.rtt_ms != null ? `${m.rtt_ms.toFixed(1)} ms` : "—";
      diagJitter.textContent = m.jitter_ms != null ? `±${m.jitter_ms.toFixed(1)} ms` : "—";
      diagBuffer.textContent = `${Math.round(m.buffer_ms)} ms`;
      diagSr.textContent = m.output_sample_rate ? `${(m.output_sample_rate / 1000).toFixed(1)} kHz` : "—";
      diagPkts.textContent = m.packets_dropped > 0
        ? `${m.packets_received} (${m.packets_dropped} drop)`
        : String(m.packets_received);
      diagOffset.textContent = m.offset_ms != null ? `${m.offset_ms >= 0 ? "+" : ""}${m.offset_ms.toFixed(1)} ms` : "—";

      if (m.rtt_ms != null && m.jitter_ms != null) {
        if (m.jitter_ms < 8) {
          syncPill.className = "pill pill-emerald";
          syncPill.innerHTML = `<span class="dot dot-pulse"></span>Locked · ±${m.jitter_ms.toFixed(1)} ms`;
        } else {
          syncPill.className = "pill pill-amber";
          syncPill.innerHTML = `<span class="dot"></span>Wi-Fi Jitter ±${m.jitter_ms.toFixed(1)} ms`;
        }
      }
    },
  });

  client.volume = savedVol;
  client.delayMs = savedDelay;
  client.channelMode = savedCh;

  function setChannelUI(mode) {
    for (const b of chGroup.querySelectorAll(".seg-btn")) {
      b.classList.toggle("active", b.getAttribute("data-mode") === mode);
    }
  }
  setChannelUI(savedCh);

  function renderPlayback(pb) {
    if (!pb) return;
    const playing = pb.status === "playing";
    powerBtn.classList.toggle("playing", client.audioReady && playing);

    if (pb.track) {
      nowTitle.textContent = pb.track.title;
      nowSub.textContent = playing
        ? (client.audioReady ? "Playing in multi-room sync" : "Playing in room — tap above to listen")
        : `${pb.status.charAt(0).toUpperCase() + pb.status.slice(1)} · ${pb.track.artist}`;
      nowFormat.textContent = pb.track.format_label;
      if (pb.track.is_lossless) {
        losslessBadge.className = "pill pill-emerald";
        losslessBadge.textContent = "Lossless PCM";
      } else {
        losslessBadge.className = "pill pill-amber";
        losslessBadge.textContent = "Lossy Source";
      }
      losslessBadge.classList.remove("hidden");
    } else {
      nowTitle.textContent = client.audioReady ? "Ready for Audio" : "Standby";
      nowSub.textContent = client.audioReady ? "Waiting for controller to start playback" : "Tap above to unlock lossless Wi-Fi audio";
      nowFormat.textContent = "—";
      losslessBadge.classList.add("hidden");
    }
  }

  powerBtn.addEventListener("click", async () => {
    if (!client.audioReady) {
      try {
        await client.enableSpeakerAudio();
        powerBtn.classList.add("active");
        powerLabel.textContent = "Speaker Active";
        showToast("Lossless speaker enabled!");
        renderPlayback(client.playback);
      } catch (err) {
        showToast(err.message || "Could not start audio");
      }
    } else {
      client.disableSpeakerAudio();
      powerBtn.classList.remove("active", "playing");
      powerLabel.textContent = "Tap to Enable";
      showToast("Speaker paused");
      renderPlayback(client.playback);
    }
  });

  nameInput.addEventListener("change", () => {
    const val = nameInput.value.trim() || `${detectDeviceHint()} Speaker`;
    localStorage.setItem("airwave_speaker_name", val);
    client.updateSelf({ name: val });
  });

  volSlider.addEventListener("input", () => {
    const v = Number(volSlider.value);
    volVal.textContent = `${Math.round(v * 100)}%`;
    localStorage.setItem("airwave_speaker_vol", String(v));
    client.updateSelf({ volume: v });
  });

  muteBtn.addEventListener("click", () => {
    const nextMuted = !client.muted;
    muteBtn.textContent = nextMuted ? "Unmute" : "Mute";
    muteBtn.classList.toggle("btn-danger", nextMuted);
    client.updateSelf({ muted: nextMuted });
  });

  function applyDelay(d) {
    const clamped = Math.max(-250, Math.min(250, Math.round(d)));
    delaySlider.value = String(clamped);
    delayVal.textContent = `${clamped > 0 ? "+" : ""}${clamped}ms`;
    localStorage.setItem("airwave_speaker_delay", String(clamped));
    client.updateSelf({ delay_ms: clamped });
  }

  delaySlider.addEventListener("input", () => applyDelay(Number(delaySlider.value)));
  delayMinusBtn.addEventListener("click", () => applyDelay(client.delayMs - 5));
  delayPlusBtn.addEventListener("click", () => applyDelay(client.delayMs + 5));

  chGroup.addEventListener("click", (ev) => {
    const btn = ev.target.closest("[data-mode]");
    if (!btn) return;
    const mode = btn.getAttribute("data-mode");
    setChannelUI(mode);
    localStorage.setItem("airwave_speaker_ch", mode);
    client.updateSelf({ channel_mode: mode });
  });

  // Smooth local audio level bar
  function animateMeter() {
    const level = client.getLevel();
    levelFill.style.width = `${Math.round(level * 100)}%`;
    requestAnimationFrame(animateMeter);
  }
  requestAnimationFrame(animateMeter);

  client.connect();
})();
