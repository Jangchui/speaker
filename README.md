# AirWave Lossless — Wi-Fi Multi-Room Wireless Speaker

Turn any Wi-Fi-connected phone, tablet, or laptop into a synchronized **lossless** wireless speaker — with **zero apps to install** on the receiving devices and **zero third-party Python dependencies** on the server.

## Features

- **True Lossless Audio Pipeline**: Decodes FLAC, WAV, ALAC (`.m4a`), AIFF, WavPack, APE, and TTA via `ffmpeg` and streams **uncompressed 16-bit or 24-bit integer PCM** at the track's **native sample rate** (44.1 kHz, 48 kHz, 88.2 kHz, 96 kHz, etc.) directly into each browser's Web Audio engine. Zero lossy MP3/AAC/Opus re-encoding anywhere.
- **Multi-Room Synchronized Playback**:
  - Server monotonic master clock paired with continuous **NTP-style SNTP probes** and lowest-RTT outlier rejection against Wi-Fi jitter.
  - Sample-indexed 32-byte `LSPK` binary audio packets scheduled ahead of time onto each browser's hardware audio clock (`AudioContext.getOutputTimestamp()`).
  - Automatic late-packet offset recovery prevents cumulative drift across long listening sessions.
- **Browser Receivers (Zero Install)**: Open `/speaker` on any phone, tablet, or laptop on the same Wi-Fi, tap **Enable Speaker**, and it joins the room immediately.
- **Stereo Pair & Per-Device Calibration**:
  - Independent **Delay Trim (`-250 ms` to `+250 ms`)** per speaker to align different phone/laptop/Bluetooth DAC latencies.
  - **Channel Routing (`Stereo`, `Left`, `Right`, `Mono`)** so two phones or laptops can act as a left/right stereo pair.
  - One-click **Test Sync Pulse** button plays a simultaneous crisp chime on every speaker so you can align rooms by ear.
- **Built-in Reference Tracks**: Ships with synthesized 24-bit / 48 kHz stereo test tracks (*Sync Pulse & Stereo Check* and *Warm Ambient Chords*) so you can test multi-room sync immediately before adding your own music.
- **Drag-and-Drop Library Upload**: Upload local FLAC/WAV/ALAC files directly from the Controller UI, or point `--music-dir` at an existing music folder.

## Requirements

- **Python 3.10+** (standard library only — no `pip install` needed)
- **ffmpeg** and **ffprobe** available in `PATH`
- Any modern web browser on receiving devices (Chrome, Safari, Firefox, Edge)

## Quick Start

```bash
cd /home/jpan/wirelessSpeaker
python3 server.py
```

Or point it at an existing folder of lossless music:

```bash
python3 server.py --music-dir /path/to/your/flac-library --port 8080
```

When started, the server prints the exact LAN URLs for your Wi-Fi network:

```text
Controller : http://192.168.1.42:8080/
Speaker UI : http://192.168.1.42:8080/speaker
```

1. Open the **Speaker UI** URL on every phone, tablet, or laptop you want to turn into a speaker.
2. Tap **Tap to Enable** on each device (required once by browsers to unlock audio output).
3. Open the **Controller** URL, press **Test Sync Pulse** to verify alignment, or play a built-in test track / upload your own FLAC/WAV/ALAC files!

## Bandwidth Notes

Uncompressed PCM uses very modest Wi-Fi bandwidth:

| Format | Bitrate | Bytes / sec |
|---|---|---|
| 16-bit / 44.1 kHz Stereo (CD) | 1.41 Mbps | ~176 KB/s |
| 16-bit / 48 kHz Stereo | 1.54 Mbps | ~192 KB/s |
| 24-bit / 48 kHz Stereo | 2.30 Mbps | ~288 KB/s |
| 24-bit / 96 kHz Stereo (Hi-Res) | 4.61 Mbps | ~576 KB/s |

Each speaker receives its own stream directly over your LAN Wi-Fi, so 5+ simultaneous speakers easily stay well within typical 5 GHz Wi-Fi capacity.

## CLI Options

```text
--host HOST         Bind address (default: 0.0.0.0)
--port PORT         HTTP/WebSocket port (default: 8080)
--music-dir PATH    Folder scanned recursively for audio files (default: ./music)
--chunk-ms MS       PCM packet duration in ms (default: 200)
--buffer-ms MS      Lookahead buffer sent to speakers in ms (default: 1800)
--lead-in-ms MS     Simultaneous start lead-in delay in ms (default: 900)
--ssl-cert FILE     Optional TLS certificate PEM for HTTPS / WSS
--ssl-key FILE      Optional TLS private key PEM for HTTPS / WSS
```

> **Tip**: Enabling `--ssl-cert` / `--ssl-key` unlocks Screen Wake Lock (`navigator.wakeLock`) on mobile browsers so phones keep their screens awake automatically while acting as speakers.

## Tuning Multi-Room Sync

- If one speaker sounds slightly **early** compared to others, give that speaker a **positive** delay trim (e.g. `+15 ms`).
- If one speaker sounds slightly **late**, give it a **negative** delay trim (e.g. `-15 ms`), or add the equivalent positive delay to the faster speaker.
- On busy 2.4 GHz Wi-Fi networks, open **Sync Tuning** in the Controller and bump **Lookahead Buffer** to `2500 ms` and **Lead-in Delay** to `1200 ms`.
- If a firewall is active on the host machine, allow inbound TCP traffic on your chosen port (default `8080`).

## Architecture

```text
server.py            HTTP static, raw streaming upload, REST API, WebSocket upgrade
ws.py                Zero-dependency RFC 6455 WebSocket implementation (asyncio)
audio.py             ffprobe metadata extraction, ffmpeg lossless PCM stream, built-in 24-bit generators
hub.py               Master monotonic clock, speaker registry, packet scheduler, LSPK binary framing
web/audio-engine.js  SNTP clock sync, lowest-RTT filter, lossless PCM -> Float32 decoder & Web Audio scheduler
web/controller.js    Library, upload progress, transport, live speaker health & remote calibration
web/speaker.js       Mobile-friendly receiver UI, wake lock, local calibration & sync diagnostics
```

### Wire Format (`LSPK` 32-Byte Little-Endian Header)

| Offset | Type | Field |
|---|---|---|
| 0 | `uint32` | Magic (`0x4C53504B` / `"LSPK"`) |
| 4 | `uint8` | Version (`1`) |
| 5 | `uint8` | Bits per sample (`16` or `24`) |
| 6 | `uint8` | Channels (`1` or `2`) |
| 7 | `uint8` | Flags (`0x01` = one-shot sync pulse) |
| 8 | `uint32` | Track ID |
| 12 | `uint32` | Playback generation |
| 16 | `uint32` | Sample rate (Hz) |
| 20 | `uint32` | Frame count in this packet |
| 24 | `uint64` | Start frame index within track |
| 32.. | `bytes` | Interleaved little-endian PCM payload (`s16le` or `s24le`) |
