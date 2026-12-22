# AirWave Wireless Speaker (Windows Desktop App)

A native Windows GUI app that turns your Windows laptop into a **lossless Wi-Fi wireless speaker** for **any app on your Android phone** (Spotify, YouTube, Tidal, Apple Music, local FLAC players, etc.) — **no WSL, no terminal commands, and no app to install on your phone**.

It streams **uncompressed 16-bit LE PCM (`raw`)** or **FLAC** over your local Wi-Fi using Android's built-in Wireless Debugging + `scrcpy`.

## Launch on Windows

1. Open this folder from Windows File Explorer:
   ```text
   \\wsl$\Debian\home\jpan\wirelessSpeaker\windows_app
   ```
   *(Or copy the `windows_app` folder anywhere on Windows, e.g. your Desktop.)*
2. Double-click **`Launch_LosslessSpeaker.bat`**.
   - Requires standard **Python 3** on Windows (`winget install Python.Python.3.12` if not already installed).
   - Zero `pip install` packages required — uses built-in `tkinter`.
3. If `scrcpy` / `adb` aren't installed yet, click the yellow **One-Click Install (winget)** button inside the app.

### Optional: Build a Standalone `.exe`
Double-click **`build_exe.bat`** on Windows to produce `dist\AirWaveWirelessSpeaker.exe`.

## First-Time Pairing (Done Once)

1. On your Android phone (same Wi-Fi network):
   - **Settings → About phone** → tap **Build number** 7 times.
   - **Settings → System → Developer options → Wireless debugging → ON**.
   - Tap **Pair device with pairing code**.
2. In the Windows app:
   - Click **Auto-Detect Phone** (fills the Pairing IP:Port automatically, or type it in).
   - Type the **6-digit code** and click **Pair Phone**.

## Daily Use

1. Open **AirWave Wireless Speaker** (`Launch_LosslessSpeaker.bat`).
2. Click **▶ Start Speaker** — any audio you play on your phone streams losslessly straight out of your Windows laptop speakers!

## Quality Options

| Codec | Quality | Notes |
|---|---|---|
| **RAW PCM** *(default)* | Uncompressed 16-bit LE lossless | Highest fidelity, zero encoding artifacts (~1.5 Mbps Wi-Fi) |
| **FLAC** | Compressed lossless | Bit-exact lossless with lower Wi-Fi bandwidth |
| **Opus** | Low-latency lossy | Fallback for congested/weak 2.4 GHz Wi-Fi |

- **Wi-Fi Buffer**: Default `200 ms` prevents crackles/pops. Lower to `80–120 ms` for video sync, raise to `300–400 ms` on noisy Wi-Fi.
- **Keep phone speaker on**: Uses `--audio-dup` (Android 13+) to keep audio playing on your phone too.
- **Record to file**: Saves the live stream losslessly to `recordings/` (`.wav` for RAW PCM, `.flac` for FLAC).
- **Auto-reconnect**: Automatically reconnects if Wi-Fi briefly drops.
