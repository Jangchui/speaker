"""Unit tests for the AirWave Windows Wireless Speaker GUI logic."""

from __future__ import annotations

import shutil
import sys
import tempfile
import unittest
from pathlib import Path

APP_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(APP_DIR))

from lossless_speaker_app import (
    AppConfig,
    build_scrcpy_command,
    parse_adb_devices,
    parse_mdns_services,
    recording_extension,
    validate_endpoint,
)


class TestWindowsSpeakerLogic(unittest.TestCase):
    def test_parse_mdns_services(self) -> None:
        sample = """
List of discovered mdns services
adb-R5CT1234-XYZ\t_adb-tls-connect._tcp\t192.168.29.50:41234
adb-R5CT1234-XYZ\t_adb-tls-pairing._tcp.\t192.168.29.50:37891
adb-R5CT1234-XYZ\t_adb-tls-connect._tcp\t192.168.29.50:41234
"""
        parsed = parse_mdns_services(sample)
        self.assertEqual([e["addr"] for e in parsed["connect"]], ["192.168.29.50:41234"])
        self.assertEqual([e["addr"] for e in parsed["pairing"]], ["192.168.29.50:37891"])

    def test_parse_adb_devices(self) -> None:
        sample = """
* daemon started successfully
List of devices attached
192.168.29.50:41234\tdevice
192.168.29.99:5555\toffline
"""
        devs = parse_adb_devices(sample)
        self.assertEqual(
            devs,
            [
                {"serial": "192.168.29.50:41234", "state": "device"},
                {"serial": "192.168.29.99:5555", "state": "offline"},
            ],
        )

    def test_build_scrcpy_command_lossless_defaults(self) -> None:
        cmd = build_scrcpy_command(
            "scrcpy.exe",
            serial="192.168.29.50:41234",
            codec="raw",
            audio_source="output",
            buffer_ms=200,
        )
        self.assertEqual(
            cmd,
            [
                "scrcpy.exe",
                "--no-video",
                "--require-audio",
                "--audio-codec=raw",
                "--audio-buffer=200",
                "-s",
                "192.168.29.50:41234",
                "--audio-source=output",
            ],
        )

    def test_build_scrcpy_command_dup_and_record(self) -> None:
        rec = Path("/tmp/test.flac")
        cmd = build_scrcpy_command(
            "scrcpy",
            serial="192.168.29.50:41234",
            codec="flac",
            audio_source="output",
            buffer_ms=300,
            keep_phone_audio=True,
            record_path=rec,
        )
        self.assertIn("--audio-codec=flac", cmd)
        self.assertIn("--audio-dup", cmd)
        self.assertNotIn("--audio-source=output", cmd)
        self.assertIn(f"--record={rec}", cmd)

    def test_validate_endpoint(self) -> None:
        self.assertTrue(validate_endpoint("192.168.29.50:41234"))
        self.assertFalse(validate_endpoint("192.168.29.50"))
        self.assertFalse(validate_endpoint("not-an-ip:1234"))

    def test_recording_extension(self) -> None:
        self.assertEqual(recording_extension("raw"), ".wav")
        self.assertEqual(recording_extension("flac"), ".flac")
        self.assertEqual(recording_extension("opus"), ".opus")

    def test_config_roundtrip(self) -> None:
        tmp = Path(tempfile.mkdtemp(prefix="airwave_win_test_"))
        try:
            cfg_path = tmp / "config.json"
            cfg = AppConfig(
                phone_addr="192.168.29.50:41234",
                codec="flac",
                audio_source="playback",
                buffer_ms=250,
                keep_phone_audio=True,
                record_audio=True,
                auto_reconnect=False,
            )
            cfg.save(cfg_path)
            loaded = AppConfig.load(cfg_path)
            self.assertEqual(loaded, cfg)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    unittest.main(verbosity=2)
