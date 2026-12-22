"""Automated unit and end-to-end tests for AirWave Lossless."""

from __future__ import annotations

import asyncio
import base64
import hashlib
import json
import os
import shutil
import struct
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT))

from audio import (
    PCMStream,
    generate_sync_pulse_pcm,
    probe_audio_file,
    sanitize_filename,
)
from hub import (
    FLAG_SYNC_PULSE,
    PACKET_HEADER,
    PACKET_MAGIC,
    AudioHub,
    pack_audio_packet,
    unpack_audio_header,
)
from server import SpeakerServer
from ws import WS_GUID, compute_accept_key, encode_frame, unmask_payload


def _mask_client_frame(opcode: int, payload: bytes) -> bytes:
    """Build a valid masked client->server WebSocket frame."""
    header = bytearray([0x80 | (opcode & 0x0F)])
    n = len(payload)
    if n < 126:
        header.append(0x80 | n)
    elif n < 65536:
        header.append(0x80 | 126)
        header.extend(struct.pack("!H", n))
    else:
        header.append(0x80 | 127)
        header.extend(struct.pack("!Q", n))
    mask = b"\x37\xfa\x21\x3d"
    masked = unmask_payload(payload, mask)
    return bytes(header) + mask + masked


class MinimalTestWSClient:
    """Tiny RFC 6455 test client for verifying server end-to-end."""

    def __init__(self, host: str, port: int) -> None:
        self.host = host
        self.port = port
        self.reader: asyncio.StreamReader | None = None
        self.writer: asyncio.StreamWriter | None = None

    async def connect(self) -> None:
        self.reader, self.writer = await asyncio.open_connection(self.host, self.port)
        key = base64.b64encode(os.urandom(16)).decode("ascii")
        req = (
            "GET /ws HTTP/1.1\r\n"
            f"Host: {self.host}:{self.port}\r\n"
            "Upgrade: websocket\r\n"
            "Connection: Upgrade\r\n"
            f"Sec-WebSocket-Key: {key}\r\n"
            "Sec-WebSocket-Version: 13\r\n\r\n"
        )
        self.writer.write(req.encode("ascii"))
        await self.writer.drain()
        raw_resp = await asyncio.wait_for(self.reader.readuntil(b"\r\n\r\n"), timeout=5.0)
        assert b"101 Switching Protocols" in raw_resp, raw_resp
        expected_accept = compute_accept_key(key).encode("ascii")
        assert expected_accept in raw_resp, raw_resp

    async def send_json(self, obj: dict) -> None:
        assert self.writer is not None
        payload = json.dumps(obj).encode("utf-8")
        self.writer.write(_mask_client_frame(0x1, payload))
        await self.writer.drain()

    async def recv(self, timeout: float = 5.0) -> tuple[int, bytes | str]:
        assert self.reader is not None
        head = await asyncio.wait_for(self.reader.readexactly(2), timeout=timeout)
        opcode = head[0] & 0x0F
        masked = bool(head[1] & 0x80)
        length = head[1] & 0x7F
        if length == 126:
            length = struct.unpack("!H", await self.reader.readexactly(2))[0]
        elif length == 127:
            length = struct.unpack("!Q", await self.reader.readexactly(8))[0]
        mask = await self.reader.readexactly(4) if masked else None
        payload = await self.reader.readexactly(length) if length else b""
        if mask:
            payload = unmask_payload(payload, mask)
        if opcode == 0x1:
            return opcode, payload.decode("utf-8")
        return opcode, payload

    async def close(self) -> None:
        if self.writer:
            try:
                self.writer.write(_mask_client_frame(0x8, struct.pack("!H", 1000)))
                await self.writer.drain()
            except Exception:
                pass
            self.writer.close()
            try:
                await self.writer.wait_closed()
            except Exception:
                pass


class TestUnits(unittest.TestCase):
    def test_ws_accept_key_rfc_vector(self) -> None:
        # Official RFC 6455 test vector
        client_key = "dGhlIHNhbXBsZSBub25jZQ=="
        expected = "s3pPLMBiTxaQ9kYGzzhZRbK+xOo="
        self.assertEqual(compute_accept_key(client_key), expected)

    def test_ws_mask_roundtrip(self) -> None:
        data = b"Lossless 24-bit PCM Audio Stream!"
        mask = b"\x12\x34\x56\x78"
        masked = unmask_payload(data, mask)
        self.assertNotEqual(masked, data)
        self.assertEqual(unmask_payload(masked, mask), data)

    def test_ws_encode_frame_lengths(self) -> None:
        f_small = encode_frame(0x2, b"abc")
        self.assertEqual(f_small[0], 0x82)
        self.assertEqual(f_small[1], 3)
        f_med = encode_frame(0x2, b"x" * 300)
        self.assertEqual(f_med[1], 126)
        self.assertEqual(struct.unpack("!H", f_med[2:4])[0], 300)

    def test_packet_header_layout(self) -> None:
        self.assertEqual(PACKET_HEADER.size, 32)
        pcm = b"\x00\x01\x02\x03\x04\x05" * 10
        pkt = pack_audio_packet(
            track_id=7,
            generation=42,
            sample_rate=96000,
            bits_per_sample=24,
            channels=2,
            start_frame=192000,
            frame_count=10,
            pcm_bytes=pcm,
            flags=FLAG_SYNC_PULSE,
        )
        self.assertEqual(len(pkt), 32 + len(pcm))
        # Verify exact byte offsets match web/audio-engine.js
        self.assertEqual(struct.unpack_from("<I", pkt, 0)[0], PACKET_MAGIC)
        self.assertEqual(pkt[4], 1)
        self.assertEqual(pkt[5], 24)
        self.assertEqual(pkt[6], 2)
        self.assertEqual(pkt[7], FLAG_SYNC_PULSE)
        self.assertEqual(struct.unpack_from("<I", pkt, 8)[0], 7)
        self.assertEqual(struct.unpack_from("<I", pkt, 12)[0], 42)
        self.assertEqual(struct.unpack_from("<I", pkt, 16)[0], 96000)
        self.assertEqual(struct.unpack_from("<I", pkt, 20)[0], 10)
        self.assertEqual(struct.unpack_from("<Q", pkt, 24)[0], 192000)
        info = unpack_audio_header(pkt)
        self.assertEqual(info["frame_count"], 10)
        self.assertEqual(info["start_frame"], 192000)
        self.assertEqual(info["payload_size"], len(pcm))

    def test_sanitize_filename(self) -> None:
        self.assertEqual(sanitize_filename("../../evil/My Song (24-bit).FLAC"), "My Song (24-bit).flac")
        with self.assertRaises(ValueError):
            sanitize_filename("malware.exe")

    def test_sync_pulse_pcm_size(self) -> None:
        pcm = generate_sync_pulse_pcm(48000, 180)
        self.assertEqual(len(pcm), int(48000 * 0.180) * 6)


class TestEndToEnd(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self) -> None:
        self.tmp_dir = Path(tempfile.mkdtemp(prefix="airwave_test_"))
        self.hub = AudioHub(
            music_dir=self.tmp_dir,
            chunk_ms=100,
            buffer_ahead_ms=1000,
            lead_in_ms=250,
        )
        await self.hub.initialize()
        self.server = SpeakerServer(self.hub, "127.0.0.1", 0)
        await self.server.start()
        self.port = self.server.port

    async def asyncTearDown(self) -> None:
        await self.server.stop()
        shutil.rmtree(self.tmp_dir, ignore_errors=True)

    async def _http_request(
        self,
        method: str,
        path: str,
        body: bytes = b"",
        headers: dict[str, str] | None = None,
    ) -> tuple[str, bytes]:
        reader, writer = await asyncio.open_connection("127.0.0.1", self.port)
        hdrs = {
            "Host": f"127.0.0.1:{self.port}",
            "Content-Length": str(len(body)),
            "Connection": "close",
        }
        if headers:
            hdrs.update(headers)
        req = f"{method} {path} HTTP/1.1\r\n" + "".join(f"{k}: {v}\r\n" for k, v in hdrs.items()) + "\r\n"
        writer.write(req.encode("ascii") + body)
        await writer.drain()
        raw_head = await asyncio.wait_for(reader.readuntil(b"\r\n\r\n"), timeout=5.0)
        resp_body = await asyncio.wait_for(reader.read(), timeout=10.0)
        writer.close()
        await writer.wait_closed()
        status_line = raw_head.split(b"\r\n")[0].decode("ascii")
        return status_line, resp_body

    async def _generate_test_flac(self, sample_rate: int = 48000, duration: float = 0.6) -> bytes:
        out_path = self.tmp_dir / "_gen.flac"
        proc = await asyncio.create_subprocess_exec(
            "ffmpeg", "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", f"sine=frequency=440:sample_rate={sample_rate}:duration={duration}",
            "-ac", "2", "-sample_fmt", "s32", "-c:a", "flac", "-bits_per_raw_sample", "24",
            str(out_path),
        )
        rc = await proc.wait()
        self.assertEqual(rc, 0)
        data = out_path.read_bytes()
        out_path.unlink()
        return data

    async def test_static_pages_and_state_api(self) -> None:
        status, body = await self._http_request("GET", "/")
        self.assertIn("200 OK", status)
        self.assertIn(b"AirWave Lossless", body)

        status, body = await self._http_request("GET", "/speaker")
        self.assertIn("200 OK", status)
        self.assertIn(b"Wireless Speaker", body)

        status, body = await self._http_request("GET", "/static/audio-engine.js")
        self.assertIn("200 OK", status)
        self.assertIn(b"0x4c53504b", body)

        # Path traversal protection
        status, _ = await self._http_request("GET", "/static/../server.py")
        self.assertIn("403 Forbidden", status)

        status, body = await self._http_request("GET", "/api/state")
        self.assertIn("200 OK", status)
        state = json.loads(body)
        self.assertGreaterEqual(len(state["library"]), 2)
        self.assertTrue(state["library"][0]["is_builtin"])

    async def test_upload_flac_and_multiroom_lossless_sync(self) -> None:
        # 1. Generate a real 24-bit / 48 kHz stereo FLAC and upload it over HTTP
        flac_bytes = await self._generate_test_flac(48000, 0.8)
        status, resp = await self._http_request(
            "POST",
            "/api/upload",
            body=flac_bytes,
            headers={"X-Filename": "Test%20Sine%2024bit.flac"},
        )
        self.assertIn("201 Created", status, resp)
        uploaded = json.loads(resp)["track"]
        self.assertTrue(uploaded["is_lossless"])
        self.assertEqual(uploaded["codec"], "flac")
        self.assertEqual(uploaded["sample_rate"], 48000)
        self.assertEqual(uploaded["stream_bit_depth"], 24)
        self.assertEqual(uploaded["channels"], 2)

        # 2. Connect Controller + 2 Speaker clients
        ctrl = MinimalTestWSClient("127.0.0.1", self.port)
        spk1 = MinimalTestWSClient("127.0.0.1", self.port)
        spk2 = MinimalTestWSClient("127.0.0.1", self.port)
        await ctrl.connect()
        await spk1.connect()
        await spk2.connect()

        try:
            await ctrl.send_json({"type": "hello", "role": "controller", "name": "Laptop"})
            await spk1.send_json({"type": "hello", "role": "speaker", "name": "Phone A", "channel_mode": "left"})
            await spk2.send_json({"type": "hello", "role": "speaker", "name": "Phone B", "channel_mode": "right"})
            await spk1.send_json({"type": "speaker_ready", "ready": True, "output_sample_rate": 48000})
            await spk2.send_json({"type": "speaker_ready", "ready": True, "output_sample_rate": 48000})

            # 3. Verify SNTP clock sync handshake works
            await spk1.send_json({"type": "sync", "id": 99, "t0": 1234.5})
            sync_ack = None
            for _ in range(10):
                op, data = await spk1.recv()
                if op == 1:
                    msg = json.loads(data)
                    if msg.get("type") == "sync_ack" and msg.get("id") == 99:
                        sync_ack = msg
                        break
            self.assertIsNotNone(sync_ack)
            self.assertEqual(sync_ack["t0"], 1234.5)
            self.assertGreaterEqual(sync_ack["t2"], sync_ack["t1"])

            # 4. Trigger playback of the uploaded 24-bit FLAC
            await ctrl.send_json({"type": "play", "track_id": uploaded["id"], "position_sec": 0.0})

            async def first_audio_packet(client: MinimalTestWSClient) -> bytes:
                for _ in range(25):
                    op, payload = await client.recv(timeout=5.0)
                    if op == 2:
                        assert isinstance(payload, bytes)
                        return payload
                raise AssertionError("Did not receive binary audio packet")

            p1, p2 = await asyncio.gather(first_audio_packet(spk1), first_audio_packet(spk2))

            # BOTH speakers MUST receive the EXACT bit-identical lossless PCM chunk!
            self.assertEqual(p1, p2)
            hdr = unpack_audio_header(p1)
            self.assertEqual(hdr["track_id"], uploaded["id"])
            self.assertEqual(hdr["sample_rate"], 48000)
            self.assertEqual(hdr["bits_per_sample"], 24)
            self.assertEqual(hdr["channels"], 2)
            self.assertEqual(hdr["start_frame"], 0)
            self.assertEqual(hdr["payload_size"], hdr["frame_count"] * 2 * 3)

            # 5. Trigger simultaneous sync pulse
            await ctrl.send_json({"type": "sync_pulse"})

            async def wait_sync_pulse_pkt(client: MinimalTestWSClient) -> dict:
                for _ in range(30):
                    op, payload = await client.recv(timeout=5.0)
                    if op == 2:
                        assert isinstance(payload, bytes)
                        info = unpack_audio_header(payload)
                        if info["flags"] & FLAG_SYNC_PULSE:
                            return info
                raise AssertionError("Did not receive sync pulse packet")

            sp1, sp2 = await asyncio.gather(wait_sync_pulse_pkt(spk1), wait_sync_pulse_pkt(spk2))
            self.assertEqual(sp1["generation"], sp2["generation"])
            self.assertEqual(sp1["bits_per_sample"], 24)

            # 6. Verify deleting uploaded file removes it cleanly
            status, _ = await self._http_request("DELETE", f"/api/library/{uploaded['id']}")
            self.assertIn("200 OK", status)
            self.assertFalse((self.tmp_dir / "Test Sine 24bit.flac").exists())
        finally:
            await ctrl.close()
            await spk1.close()
            await spk2.close()

    async def test_builtin_tracks_stream_losslessly(self) -> None:
        tracks = self.hub.tracks
        self.assertEqual(len(tracks), 2)
        for t in tracks:
            stream = PCMStream(t, seek_sec=0.0, chunk_ms=100)
            chunks = 0
            async for start_frame, count, pcm in stream:
                self.assertEqual(start_frame, chunks * count)
                self.assertEqual(len(pcm), count * 2 * 3)
                chunks += 1
                if chunks >= 3:
                    await stream.close()
                    break
            self.assertEqual(chunks, 3)


if __name__ == "__main__":
    unittest.main(verbosity=2)
