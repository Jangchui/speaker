# AirWave Bluetooth Speaker

Standalone Windows Bluetooth A2DP Speaker (`AirWaveReceiver.exe`) with strict single-device allow/block control, plus an optional tiny Android Bluetooth Volume Sync helper (`AirWaveVolumeSync.apk`).

## Features
- **Windows Bluetooth Speaker (`receiver_win/`):** Turns Windows 10 (2004+) / Windows 11 into a Bluetooth A2DP speaker (`AudioPlaybackConnection`). All phone apps play through Windows with the phone speaker silent and no recording prompts.
- **Strict single-device control:** Only one paired device is allowed to play at a time. Select a device and click **Allow & Play** to authorize it; all other devices are disconnected and blocked (persisted in `%APPDATA%\AirWaveBluetoothSpeaker\device_policy.json`).
- **Optional Volume Sync helper (`android_volume_sync/`):** Tiny Bluetooth RFCOMM helper APK that keeps your phone's hardware volume buttons, the AirWave slider, and Windows Master Volume in sync (no audio, no `RECORD_AUDIO`, no `MediaProjection`, no Internet).
- **Compact builds:** Compressed single-file Windows EXE (`EnableCompressionInSingleFile=true`, English-only satellites, invariant globalization) and R8-minified, resource-shrunk Android APK (no Material dependency).

## Codec Note
Windows' native `AudioPlaybackConnection` stack negotiates the highest supported codec automatically (**aptX Classic / AAC / SBC** depending on adapter & driver). **aptX Lossless** is not natively supported by Windows' built-in Bluetooth stack.
