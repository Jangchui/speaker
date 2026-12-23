# AirWave Bluetooth Speaker

Standalone compressed Windows Bluetooth A2DP Speaker (`AirWaveReceiver.exe`) with strict single-device allow/block control. No phone app required.

## Features
- **Native Bluetooth Speaker (`receiver_win/`):** Turns Windows 10 (2004+) / Windows 11 into a Bluetooth A2DP speaker (`AudioPlaybackConnection`). All phone apps play through Windows with the phone speaker silent and zero recording prompts.
- **Strict single-device control:** Only one paired device is allowed to play at a time. Select a device and click **Allow & Play** to authorize it; all other devices are disconnected and blocked (persisted in `%APPDATA%\AirWaveBluetoothSpeaker\device_policy.json`).
- **Windows Master Volume & System Tray:** Clean local volume slider + mute, auto-reconnect for the allowed device, optional *Start with Windows*, and minimizes quietly to the system tray.
- **Compact build:** Compressed single-file EXE (`EnableCompressionInSingleFile=true`, English-only satellites, invariant globalization, no debug symbols).

## Codec Note
Windows' native `AudioPlaybackConnection` stack negotiates the highest supported codec automatically (**aptX Classic / AAC / SBC** depending on adapter & driver). **aptX Lossless** is not natively supported by Windows' built-in Bluetooth stack.
