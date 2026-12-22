(function () {
  "use strict";

  const { AirWaveClient, formatTime } = window.AirWave;

  const el = (id) => document.getElementById(id);
  const connPill = el("connPill");
  const speakerUrlText = el("speakerUrlText");
  const copyUrlBtn = el("copyUrlBtn");
  const statusPill = el("statusPill");
  const losslessPill = el("losslessPill");
  const formatPill = el("formatPill");
  const nowTitle = el("nowTitle");
  const nowArtist = el("nowArtist");
  const prevBtn = el("prevBtn");
  const playPauseBtn = el("playPauseBtn");
  const playIcon = el("playIcon");
  const pauseIcon = el("pauseIcon");
  const stopBtn = el("stopBtn");
  const nextBtn = el("nextBtn");
  const seekSlider = el("seekSlider");
  const elapsedText = el("elapsedText");
  const durationText = el("durationText");
  const masterVolSlider = el("masterVolSlider");
  const masterVolText = el("masterVolText");
  const repeatBtn = el("repeatBtn");
  const syncPulseBtn = el("syncPulseBtn");
  const toggleTuningBtn = el("toggleTuningBtn");
  const tuningPanel = el("tuningPanel");
  const leadInSlider = el("leadInSlider");
  const leadInVal = el("leadInVal");
  const bufferSlider = el("bufferSlider");
  const bufferVal = el("bufferVal");
  const trackList = el("trackList");
  const trackCountPill = el("trackCountPill");
  const speakerList = el("speakerList");
  const speakerCountPill = el("speakerCountPill");
  const rescanBtn = el("rescanBtn");
  const uploadZone = el("uploadZone");
  const fileInput = el("fileInput");
  const uploadProgressWrap = el("uploadProgressWrap");
  const uploadProgressBar = el("uploadProgressBar");
  const uploadStatusText = el("uploadStatusText");
  const toastEl = el("toast");

  let appState = null;
  let seeking = false;
  let draggingSpeakerControl = false;
  let pendingSpeakersRender = false;
  let toastTimer = null;

  function showToast(msg) {
    toastEl.textContent = msg;
    toastEl.classList.add("show");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => toastEl.classList.remove("show"), 2600);
  }

  function escapeHtml(s) {
    return String(s || "").replace(/[&<>"']/g, (c) => ({
      "&": "&amp;",
      "<": "&lt;",
      ">": "&gt;",
      '"': "&quot;",
      "'": "&#39;",
    }[c]));
  }

  const client = new AirWaveClient({
    role: "controller",
    name: "Controller",
    onConnection(ok) {
      connPill.className = ok ? "pill pill-emerald" : "pill pill-rose";
      connPill.innerHTML = ok
        ? '<span class="dot dot-pulse"></span>Connected'
        : '<span class="dot"></span>Reconnecting';
    },
    onState(state) {
      appState = state;
      renderAll();
    },
    onPlayback(pb) {
      if (!appState) appState = { library: [], speakers: [], server: {} };
      appState.playback = pb;
      renderPlayback();
      renderLibrary();
    },
    onSpeakers(speakers) {
      if (!appState) appState = { library: [], playback: {}, server: {} };
      appState.speakers = speakers;
      renderSpeakers();
    },
  });

  function renderAll() {
    if (!appState) return;
    const spkUrl = (appState.server && appState.server.speaker_url) || `${location.origin}/speaker`;
    speakerUrlText.textContent = spkUrl;
    renderPlayback();
    renderLibrary();
    renderSpeakers();
  }

  function renderPlayback() {
    const pb = appState && appState.playback;
    if (!pb) return;
    const track = pb.track;

    if (pb.status === "playing") {
      statusPill.className = "pill pill-emerald";
      statusPill.innerHTML = '<span class="dot dot-pulse"></span>Playing';
      playIcon.classList.add("hidden");
      pauseIcon.classList.remove("hidden");
    } else if (pb.status === "paused") {
      statusPill.className = "pill pill-amber";
      statusPill.textContent = "Paused";
      playIcon.classList.remove("hidden");
      pauseIcon.classList.add("hidden");
    } else {
      statusPill.className = "pill pill-muted";
      statusPill.textContent = "Stopped";
      playIcon.classList.remove("hidden");
      pauseIcon.classList.add("hidden");
    }

    if (track) {
      nowTitle.textContent = track.title;
      nowArtist.textContent = `${track.artist}${track.album ? " · " + track.album : ""}`;
      formatPill.textContent = track.format_label;
      if (track.is_lossless) {
        losslessPill.className = "pill pill-emerald";
        losslessPill.textContent = "Lossless PCM";
      } else {
        losslessPill.className = "pill pill-amber";
        losslessPill.textContent = "Lossy Source";
      }
      losslessPill.classList.remove("hidden");
      seekSlider.max = track.duration > 0 ? track.duration : 100;
      durationText.textContent = formatTime(track.duration || 0);
    } else {
      nowTitle.textContent = "Select a lossless track";
      nowArtist.textContent = "Ready to stream to every Wi-Fi speaker in sync";
      losslessPill.classList.add("hidden");
      formatPill.textContent = "—";
      durationText.textContent = "0:00";
    }

    masterVolSlider.value = pb.master_volume ?? 1;
    masterVolText.textContent = `${Math.round((pb.master_volume ?? 1) * 100)}%`;

    const modeLabels = { off: "Repeat: Off", one: "Repeat: One", all: "Repeat: All" };
    repeatBtn.textContent = modeLabels[pb.repeat_mode] || "Repeat: All";

    if (typeof pb.lead_in_ms === "number") {
      leadInSlider.value = pb.lead_in_ms;
      leadInVal.textContent = `${pb.lead_in_ms} ms`;
    }
    if (typeof pb.buffer_ahead_ms === "number") {
      bufferSlider.value = pb.buffer_ahead_ms;
      bufferVal.textContent = `${pb.buffer_ahead_ms} ms`;
    }
  }

  function renderLibrary() {
    const tracks = (appState && appState.library) || [];
    const curId = appState && appState.playback ? appState.playback.track_id : null;
    trackCountPill.textContent = String(tracks.length);

    if (!tracks.length) {
      trackList.innerHTML = '<div class="empty-state"><strong>No tracks found</strong>Upload a FLAC/WAV/ALAC file above or drop audio files into the music folder.</div>';
      return;
    }

    trackList.innerHTML = tracks.map((t) => {
      const isActive = t.id === curId;
      const badge = t.is_builtin
        ? '<span class="pill pill-cyan">Built-in</span>'
        : t.is_lossless
          ? '<span class="pill pill-emerald">Lossless</span>'
          : '<span class="pill pill-amber">Lossy</span>';
      const delBtn = t.is_builtin
        ? ""
        : `<button class="btn btn-sm btn-danger" data-del="${t.id}" title="Delete file">✕</button>`;
      return `
        <div class="track-row ${isActive ? "active" : ""}">
          <button class="btn btn-sm ${isActive ? "btn-primary" : ""}" data-play="${t.id}" title="Play">
            ${isActive && appState.playback.status === "playing" ? "❚❚" : "▶"}
          </button>
          <div class="track-info" data-play="${t.id}">
            <div class="track-title">${escapeHtml(t.title)}</div>
            <div class="track-meta">
              ${badge}
              <span>${escapeHtml(t.format_label)}</span>
              <span>· ${escapeHtml(t.artist)}</span>
            </div>
          </div>
          <span class="track-dur">${formatTime(t.duration)}</span>
          ${delBtn}
        </div>
      `;
    }).join("");
  }

  function renderSpeakers() {
    if (draggingSpeakerControl) {
      pendingSpeakersRender = true;
      return;
    }
    pendingSpeakersRender = false;
    const speakers = (appState && appState.speakers) || [];
    const spkUrl = (appState && appState.server && appState.server.speaker_url) || `${location.origin}/speaker`;
    speakerCountPill.textContent = String(speakers.length);

    if (!speakers.length) {
      speakerList.innerHTML = `
        <div class="empty-state">
          <strong>No speakers connected yet</strong>
          Open this URL on any phone, tablet, or laptop on your Wi-Fi and tap <em>Enable Speaker</em>:
          <div class="empty-url">${escapeHtml(spkUrl)}</div>
        </div>
      `;
      return;
    }

    speakerList.innerHTML = speakers.map((s) => {
      const readyPill = s.audio_ready
        ? '<span class="pill pill-emerald"><span class="dot dot-pulse"></span>Active</span>'
        : '<span class="pill pill-amber">Tap Enable</span>';
      const rtt = s.rtt_ms != null ? `${s.rtt_ms.toFixed(1)}ms RTT` : "syncing…";
      const jit = s.jitter_ms != null ? `±${s.jitter_ms.toFixed(1)}ms jit` : "";
      const buf = s.buffer_ms != null ? `${Math.round(s.buffer_ms)}ms buf` : "";
      const sr = s.output_sample_rate ? `${(s.output_sample_rate / 1000).toFixed(1)}kHz DAC` : "";
      const ch = s.channel_mode || "stereo";

      return `
        <div class="speaker-item" data-speaker="${escapeHtml(s.id)}">
          <div class="speaker-head">
            <div>
              <div class="speaker-name">${escapeHtml(s.name)}</div>
              <div class="speaker-sub">${escapeHtml(s.device_hint || "Browser")} · ${escapeHtml(s.remote || "")}</div>
            </div>
            ${readyPill}
          </div>

          <div class="speaker-metrics">
            <span class="metric-chip">${rtt}</span>
            ${jit ? `<span class="metric-chip">${jit}</span>` : ""}
            ${buf ? `<span class="metric-chip">${buf}</span>` : ""}
            ${sr ? `<span class="metric-chip">${sr}</span>` : ""}
          </div>

          <div class="speaker-control">
            <span class="lbl">Vol</span>
            <input type="range" min="0" max="1.5" step="0.01" value="${s.volume}" data-spk-vol="${escapeHtml(s.id)}" />
            <span class="val">${Math.round(s.volume * 100)}%</span>
            <button class="btn btn-sm ${s.muted ? "btn-danger" : ""}" data-spk-mute="${escapeHtml(s.id)}" data-muted="${s.muted ? 1 : 0}">
              ${s.muted ? "Muted" : "Mute"}
            </button>
          </div>

          <div class="speaker-control">
            <span class="lbl">Delay</span>
            <button class="btn btn-sm" data-spk-nudge="${escapeHtml(s.id)}" data-delta="-5" data-cur="${s.delay_ms}">-5</button>
            <input type="range" min="-250" max="250" step="1" value="${s.delay_ms}" data-spk-delay="${escapeHtml(s.id)}" />
            <button class="btn btn-sm" data-spk-nudge="${escapeHtml(s.id)}" data-delta="5" data-cur="${s.delay_ms}">+5</button>
            <span class="val">${s.delay_ms > 0 ? "+" : ""}${Math.round(s.delay_ms)}ms</span>
          </div>

          <div class="speaker-control" style="justify-content:space-between">
            <span class="lbl">Channel</span>
            <div class="seg-group">
              ${["stereo", "left", "right", "mono"].map((m) => `
                <button class="seg-btn ${ch === m ? "active" : ""}" data-spk-ch="${escapeHtml(s.id)}" data-mode="${m}">
                  ${m === "stereo" ? "Stereo" : m === "left" ? "L" : m === "right" ? "R" : "Mono"}
                </button>
              `).join("")}
            </div>
          </div>
        </div>
      `;
    }).join("");
  }

  // Live playhead interpolation
  setInterval(() => {
    if (!appState || !appState.playback || seeking) return;
    const pos = client.currentPlayheadSec();
    elapsedText.textContent = formatTime(pos);
    seekSlider.value = pos;
  }, 200);

  // Events
  copyUrlBtn.addEventListener("click", async () => {
    const url = speakerUrlText.textContent;
    let copied = false;
    if (navigator.clipboard && window.isSecureContext) {
      try {
        await navigator.clipboard.writeText(url);
        copied = true;
      } catch (_) {}
    }
    if (!copied) {
      // Fallback for plain HTTP LAN origins on mobile browsers
      try {
        const ta = document.createElement("textarea");
        ta.value = url;
        ta.setAttribute("readonly", "");
        ta.style.position = "fixed";
        ta.style.opacity = "0";
        document.body.appendChild(ta);
        ta.select();
        copied = document.execCommand("copy");
        document.body.removeChild(ta);
      } catch (_) {}
    }
    showToast(copied ? "Speaker URL copied!" : `Copy: ${url}`);
  });

  playPauseBtn.addEventListener("click", () => {
    const pb = appState && appState.playback;
    if (!pb) return;
    if (pb.status === "playing") {
      client.sendJson({ type: "pause" });
    } else if (pb.track_id != null) {
      client.sendJson({ type: "play" });
    } else if (appState.library && appState.library.length) {
      client.sendJson({ type: "play", track_id: appState.library[0].id });
    }
  });

  stopBtn.addEventListener("click", () => client.sendJson({ type: "stop" }));
  prevBtn.addEventListener("click", () => client.sendJson({ type: "prev" }));
  nextBtn.addEventListener("click", () => client.sendJson({ type: "next" }));

  seekSlider.addEventListener("input", () => {
    seeking = true;
    elapsedText.textContent = formatTime(Number(seekSlider.value));
  });
  seekSlider.addEventListener("change", () => {
    seeking = false;
    client.sendJson({ type: "seek", position_sec: Number(seekSlider.value) });
  });

  masterVolSlider.addEventListener("input", () => {
    const v = Number(masterVolSlider.value);
    masterVolText.textContent = `${Math.round(v * 100)}%`;
    client.sendJson({ type: "set_master_volume", volume: v });
  });

  repeatBtn.addEventListener("click", () => {
    const order = ["all", "one", "off"];
    const cur = (appState && appState.playback && appState.playback.repeat_mode) || "all";
    const next = order[(order.indexOf(cur) + 1) % order.length];
    client.sendJson({ type: "set_repeat", mode: next });
  });

  syncPulseBtn.addEventListener("click", () => {
    client.sendJson({ type: "sync_pulse" });
    showToast("Sent simultaneous sync pulse to all active speakers");
  });

  toggleTuningBtn.addEventListener("click", () => {
    tuningPanel.classList.toggle("hidden");
  });

  leadInSlider.addEventListener("input", () => {
    leadInVal.textContent = `${leadInSlider.value} ms`;
  });
  leadInSlider.addEventListener("change", () => {
    client.sendJson({ type: "set_tuning", lead_in_ms: Number(leadInSlider.value) });
  });

  bufferSlider.addEventListener("input", () => {
    bufferVal.textContent = `${bufferSlider.value} ms`;
  });
  bufferSlider.addEventListener("change", () => {
    client.sendJson({ type: "set_tuning", buffer_ahead_ms: Number(bufferSlider.value) });
  });

  rescanBtn.addEventListener("click", async () => {
    client.sendJson({ type: "rescan" });
    showToast("Rescanning music folder…");
  });

  // Track list delegated actions
  trackList.addEventListener("click", async (ev) => {
    const delBtn = ev.target.closest("[data-del]");
    if (delBtn) {
      ev.stopPropagation();
      const tid = delBtn.getAttribute("data-del");
      const res = await fetch(`/api/library/${tid}`, { method: "DELETE" });
      if (res.ok) showToast("Track removed");
      else showToast("Could not delete track");
      return;
    }

    const playEl = ev.target.closest("[data-play]");
    if (playEl) {
      const tid = Number(playEl.getAttribute("data-play"));
      const pb = appState && appState.playback;
      if (pb && pb.track_id === tid && pb.status === "playing") {
        client.sendJson({ type: "pause" });
      } else {
        client.sendJson({ type: "play", track_id: tid, position_sec: 0 });
      }
    }
  });

  // Speaker controls delegated actions
  speakerList.addEventListener("pointerdown", (ev) => {
    if (ev.target.matches('input[type="range"]')) {
      draggingSpeakerControl = true;
    }
  });
  window.addEventListener("pointerup", () => {
    if (draggingSpeakerControl) {
      draggingSpeakerControl = false;
      if (pendingSpeakersRender) renderSpeakers();
    }
  });
  speakerList.addEventListener("change", (ev) => {
    if (ev.target.matches('input[type="range"]')) {
      draggingSpeakerControl = false;
      if (pendingSpeakersRender) renderSpeakers();
    }
  });

  speakerList.addEventListener("input", (ev) => {
    const vol = ev.target.closest("[data-spk-vol]");
    if (vol) {
      const id = vol.getAttribute("data-spk-vol");
      const v = Number(vol.value);
      const valEl = vol.parentElement.querySelector(".val");
      if (valEl) valEl.textContent = `${Math.round(v * 100)}%`;
      client.sendJson({ type: "update_speaker", speaker_id: id, volume: v });
      return;
    }
    const del = ev.target.closest("[data-spk-delay]");
    if (del) {
      const id = del.getAttribute("data-spk-delay");
      const d = Number(del.value);
      const valEl = del.parentElement.querySelector(".val");
      if (valEl) valEl.textContent = `${d > 0 ? "+" : ""}${Math.round(d)}ms`;
      client.sendJson({ type: "update_speaker", speaker_id: id, delay_ms: d });
    }
  });

  speakerList.addEventListener("click", (ev) => {
    const mute = ev.target.closest("[data-spk-mute]");
    if (mute) {
      const id = mute.getAttribute("data-spk-mute");
      const curMuted = mute.getAttribute("data-muted") === "1";
      client.sendJson({ type: "update_speaker", speaker_id: id, muted: !curMuted });
      return;
    }
    const nudge = ev.target.closest("[data-spk-nudge]");
    if (nudge) {
      const id = nudge.getAttribute("data-spk-nudge");
      const delta = Number(nudge.getAttribute("data-delta"));
      const cur = Number(nudge.getAttribute("data-cur"));
      const next = Math.max(-250, Math.min(250, cur + delta));
      client.sendJson({ type: "update_speaker", speaker_id: id, delay_ms: next });
      return;
    }
    const ch = ev.target.closest("[data-spk-ch]");
    if (ch) {
      const id = ch.getAttribute("data-spk-ch");
      const mode = ch.getAttribute("data-mode");
      client.sendJson({ type: "update_speaker", speaker_id: id, channel_mode: mode });
    }
  });

  // Raw streaming file upload with progress bar
  function uploadFiles(files) {
    const list = Array.from(files || []);
    if (!list.length) return;
    let index = 0;

    function next() {
      if (index >= list.length) {
        uploadProgressWrap.classList.add("hidden");
        uploadStatusText.classList.add("hidden");
        showToast("Upload complete!");
        return;
      }
      const file = list[index++];
      uploadProgressWrap.classList.remove("hidden");
      uploadStatusText.classList.remove("hidden");
      uploadStatusText.textContent = `Uploading ${file.name} (${index}/${list.length})…`;
      uploadProgressBar.style.width = "0%";

      const xhr = new XMLHttpRequest();
      xhr.open("POST", "/api/upload");
      xhr.setRequestHeader("X-Filename", encodeURIComponent(file.name));
      xhr.upload.addEventListener("progress", (e) => {
        if (e.lengthComputable) {
          uploadProgressBar.style.width = `${Math.round((e.loaded / e.total) * 100)}%`;
        }
      });
      xhr.addEventListener("load", () => {
        if (xhr.status >= 200 && xhr.status < 300) {
          next();
        } else {
          let err = "Upload failed";
          try { err = JSON.parse(xhr.responseText).error || err; } catch (_) {}
          showToast(err);
          next();
        }
      });
      xhr.addEventListener("error", () => {
        showToast(`Failed to upload ${file.name}`);
        next();
      });
      xhr.send(file);
    }

    next();
  }

  uploadZone.addEventListener("click", () => fileInput.click());
  fileInput.addEventListener("change", () => {
    uploadFiles(fileInput.files);
    fileInput.value = "";
  });
  uploadZone.addEventListener("dragover", (e) => {
    e.preventDefault();
    uploadZone.classList.add("dragover");
  });
  uploadZone.addEventListener("dragleave", () => uploadZone.classList.remove("dragover"));
  uploadZone.addEventListener("drop", (e) => {
    e.preventDefault();
    uploadZone.classList.remove("dragover");
    uploadFiles(e.dataTransfer.files);
  });

  client.connect();
})();
