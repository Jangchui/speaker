"""Multi-room synchronized audio hub, master clock, speaker registry, and packet scheduler."""

from __future__ import annotations

import asyncio
import json
import struct
import time
import uuid
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Optional

from audio import (
    PCMStream,
    TrackInfo,
    generate_sync_pulse_pcm,
    probe_audio_file,
    scan_music_directory,
)
from ws import WebSocket, WebSocketClosed

# Binary packet header: 32 bytes little-endian
# magic ("LSPK" = 0x4C53504B), version, bits_per_sample, channels, flags,
# track_id, generation, sample_rate, frame_count, start_frame (u64)
PACKET_MAGIC = 0x4C53504B
PACKET_VERSION = 1
FLAG_SYNC_PULSE = 0x01
PACKET_HEADER = struct.Struct("<IBBBBIIIIQ")
assert PACKET_HEADER.size == 32


def pack_audio_packet(
    track_id: int,
    generation: int,
    sample_rate: int,
    bits_per_sample: int,
    channels: int,
    start_frame: int,
    frame_count: int,
    pcm_bytes: bytes,
    flags: int = 0,
) -> bytes:
    header = PACKET_HEADER.pack(
        PACKET_MAGIC,
        PACKET_VERSION,
        bits_per_sample,
        channels,
        flags,
        track_id,
        generation,
        sample_rate,
        frame_count,
        start_frame,
    )
    return header + pcm_bytes


def unpack_audio_header(data: bytes) -> dict[str, Any]:
    if len(data) < PACKET_HEADER.size:
        raise ValueError("Packet too short")
    (
        magic,
        version,
        bits,
        channels,
        flags,
        track_id,
        generation,
        sample_rate,
        frame_count,
        start_frame,
    ) = PACKET_HEADER.unpack_from(data, 0)
    if magic != PACKET_MAGIC:
        raise ValueError("Invalid packet magic")
    return {
        "version": version,
        "bits_per_sample": bits,
        "channels": channels,
        "flags": flags,
        "track_id": track_id,
        "generation": generation,
        "sample_rate": sample_rate,
        "frame_count": frame_count,
        "start_frame": start_frame,
        "payload_size": len(data) - PACKET_HEADER.size,
    }


@dataclass
class ClientConnection:
    id: str
    ws: WebSocket
    role: str = "controller"  # "controller" | "speaker"
    name: str = "Wireless Speaker"
    device_hint: str = ""
    volume: float = 1.0
    muted: bool = False
    delay_ms: float = 0.0
    channel_mode: str = "stereo"  # "stereo" | "left" | "right" | "mono"
    audio_ready: bool = False
    rtt_ms: Optional[float] = None
    offset_ms: Optional[float] = None
    jitter_ms: Optional[float] = None
    buffer_ms: Optional[float] = None
    drift_ms: Optional[float] = None
    output_sample_rate: Optional[int] = None
    connected_at: float = field(default_factory=time.time)
    control_queue: asyncio.Queue[str] = field(default_factory=lambda: asyncio.Queue(maxsize=256))
    audio_queue: asyncio.Queue[bytes] = field(default_factory=lambda: asyncio.Queue(maxsize=48))
    writer_task: Optional[asyncio.Task[None]] = None
    closed: bool = False

    def enqueue_json(self, obj: Any) -> None:
        if self.closed:
            return
        payload = json.dumps(obj, separators=(",", ":"))
        if self.control_queue.full():
            try:
                self.control_queue.get_nowait()
            except asyncio.QueueEmpty:
                pass
        try:
            self.control_queue.put_nowait(payload)
        except asyncio.QueueFull:
            pass

    def enqueue_audio(self, packet: bytes) -> None:
        if self.closed or self.role != "speaker" or not self.audio_ready:
            return
        if self.audio_queue.full():
            try:
                self.audio_queue.get_nowait()
            except asyncio.QueueEmpty:
                pass
        try:
            self.audio_queue.put_nowait(packet)
        except asyncio.QueueFull:
            pass

    def clear_audio_queue(self) -> None:
        while True:
            try:
                self.audio_queue.get_nowait()
            except asyncio.QueueEmpty:
                break

    def to_public_dict(self) -> dict[str, Any]:
        return {
            "id": self.id,
            "name": self.name,
            "device_hint": self.device_hint,
            "volume": round(self.volume, 3),
            "muted": self.muted,
            "delay_ms": round(self.delay_ms, 1),
            "channel_mode": self.channel_mode,
            "audio_ready": self.audio_ready,
            "rtt_ms": round(self.rtt_ms, 2) if self.rtt_ms is not None else None,
            "jitter_ms": round(self.jitter_ms, 2) if self.jitter_ms is not None else None,
            "buffer_ms": round(self.buffer_ms, 1) if self.buffer_ms is not None else None,
            "drift_ms": round(self.drift_ms, 2) if self.drift_ms is not None else None,
            "output_sample_rate": self.output_sample_rate,
            "remote": self.ws.remote,
        }


class AudioHub:
    """Central coordinator for lossless multi-room playback over WebSocket."""

    def __init__(
        self,
        music_dir: Path,
        chunk_ms: int = 200,
        buffer_ahead_ms: int = 1800,
        lead_in_ms: int = 900,
    ) -> None:
        self.music_dir = music_dir
        self.chunk_ms = chunk_ms
        self.buffer_ahead_ms = buffer_ahead_ms
        self.lead_in_ms = lead_in_ms

        self._epoch = time.monotonic()
        self.clients: dict[str, ClientConnection] = {}
        self.tracks: list[TrackInfo] = []
        self.queue: list[int] = []  # track IDs
        self.queue_index: int = -1

        self.status: str = "stopped"  # "stopped" | "playing" | "paused"
        self.current_track_id: Optional[int] = None
        self.generation: int = 0
        self.stream_origin_server_ms: float = 0.0
        self.paused_position_sec: float = 0.0
        self.master_volume: float = 1.0
        self.repeat_mode: str = "all"  # "off" | "one" | "all"

        self._stream_task: Optional[asyncio.Task[None]] = None
        self._active_stream: Optional[PCMStream] = None
        self._lock = asyncio.Lock()
        self._next_custom_id = 100
        self._pulse_seq = 0
        self._lan_urls: dict[str, Any] = {}

    def set_lan_info(self, info: dict[str, Any]) -> None:
        self._lan_urls = info

    def now_ms(self) -> float:
        return (time.monotonic() - self._epoch) * 1000.0

    async def initialize(self) -> None:
        await self.rescan_library()
        if self.tracks and not self.queue:
            self.queue = [t.id for t in self.tracks]
            self.queue_index = 0
            self.current_track_id = self.tracks[0].id

    async def rescan_library(self) -> list[TrackInfo]:
        scanned = await scan_music_directory(self.music_dir)
        # Preserve stable IDs for existing file paths so active playback/queue stay valid
        existing_by_path = {t.path: t.id for t in self.tracks if t.path}
        merged: list[TrackInfo] = []
        for t in scanned:
            if t.is_builtin:
                merged.append(t)
            else:
                if t.path in existing_by_path:
                    t.id = existing_by_path[t.path]
                else:
                    t.id = self._next_custom_id
                    self._next_custom_id += 1
                merged.append(t)

        self.tracks = merged
        valid_ids = {t.id for t in self.tracks}
        self.queue = [tid for tid in self.queue if tid in valid_ids]
        if not self.queue and self.tracks:
            self.queue = [t.id for t in self.tracks]
            self.queue_index = 0
        elif self.queue_index >= len(self.queue):
            self.queue_index = len(self.queue) - 1

        self.broadcast_state()
        return self.tracks

    async def register_uploaded_file(self, path: Path) -> Optional[TrackInfo]:
        info = await probe_audio_file(path, self._next_custom_id)
        if info is None:
            return None
        # Replace if same path exists
        existing = next((t for t in self.tracks if t.path == str(path)), None)
        if existing is not None:
            info.id = existing.id
            idx = self.tracks.index(existing)
            self.tracks[idx] = info
        else:
            self._next_custom_id += 1
            self.tracks.append(info)
            self.queue.append(info.id)
        self.broadcast_state()
        return info

    async def delete_track(self, track_id: int) -> bool:
        track = self.get_track(track_id)
        if track is None or track.is_builtin or not track.path:
            return False
        if self.current_track_id == track_id and self.status == "playing":
            await self.stop()
        try:
            p = Path(track.path).resolve()
            if p.is_relative_to(self.music_dir.resolve()) and p.exists():
                p.unlink()
        except OSError:
            return False
        self.tracks = [t for t in self.tracks if t.id != track_id]
        self.queue = [tid for tid in self.queue if tid != track_id]
        if self.current_track_id == track_id:
            self.current_track_id = self.queue[0] if self.queue else None
            self.queue_index = 0 if self.queue else -1
        self.broadcast_state()
        return True

    def get_track(self, track_id: Optional[int]) -> Optional[TrackInfo]:
        if track_id is None:
            return None
        for t in self.tracks:
            if t.id == track_id:
                return t
        return None

    def current_position_sec(self) -> float:
        if self.status == "playing":
            pos = (self.now_ms() - self.stream_origin_server_ms) / 1000.0
            track = self.get_track(self.current_track_id)
            if track and track.duration > 0:
                return max(0.0, min(track.duration, pos))
            return max(0.0, pos)
        return self.paused_position_sec

    def get_playback_dict(self) -> dict[str, Any]:
        track = self.get_track(self.current_track_id)
        return {
            "status": self.status,
            "track_id": self.current_track_id,
            "track": track.to_public_dict() if track else None,
            "generation": self.generation,
            "server_now_ms": self.now_ms(),
            "stream_origin_server_ms": self.stream_origin_server_ms,
            "position_sec": round(self.current_position_sec(), 3),
            "master_volume": round(self.master_volume, 3),
            "repeat_mode": self.repeat_mode,
            "lead_in_ms": self.lead_in_ms,
            "buffer_ahead_ms": self.buffer_ahead_ms,
            "chunk_ms": self.chunk_ms,
            "queue": self.queue,
            "queue_index": self.queue_index,
        }

    def get_speakers_list(self) -> list[dict[str, Any]]:
        speakers = [c.to_public_dict() for c in self.clients.values() if c.role == "speaker"]
        speakers.sort(key=lambda s: (s["name"].lower(), s["id"]))
        return speakers

    def get_state_dict(self) -> dict[str, Any]:
        return {
            "server": self._lan_urls,
            "library": [t.to_public_dict() for t in self.tracks],
            "playback": self.get_playback_dict(),
            "speakers": self.get_speakers_list(),
        }

    def broadcast_json(self, obj: Any) -> None:
        for client in list(self.clients.values()):
            client.enqueue_json(obj)

    def broadcast_state(self) -> None:
        self.broadcast_json({"type": "state", "state": self.get_state_dict()})

    def broadcast_speakers(self) -> None:
        self.broadcast_json({"type": "speakers", "speakers": self.get_speakers_list()})

    def broadcast_playback(self) -> None:
        self.broadcast_json({"type": "playback", "playback": self.get_playback_dict()})

    async def _writer_loop(self, client: ClientConnection) -> None:
        try:
            while not client.closed:
                # Always prioritize control JSON messages over audio packets
                sent = False
                if not client.control_queue.empty():
                    msg = client.control_queue.get_nowait()
                    await client.ws.send_text(msg)
                    sent = True
                elif not client.audio_queue.empty():
                    pkt = client.audio_queue.get_nowait()
                    await client.ws.send_bytes(pkt)
                    sent = True

                if not sent:
                    ctrl_task = asyncio.create_task(client.control_queue.get())
                    audio_task = asyncio.create_task(client.audio_queue.get())
                    done, pending = await asyncio.wait(
                        {ctrl_task, audio_task},
                        return_when=asyncio.FIRST_COMPLETED,
                    )
                    for task in pending:
                        task.cancel()
                    for task in pending:
                        try:
                            await task
                        except asyncio.CancelledError:
                            pass
                    if ctrl_task in done:
                        await client.ws.send_text(ctrl_task.result())
                        if audio_task in done:
                            await client.ws.send_bytes(audio_task.result())
                    elif audio_task in done:
                        await client.ws.send_bytes(audio_task.result())
        except (WebSocketClosed, asyncio.CancelledError):
            pass
        except Exception:
            pass
        finally:
            client.closed = True
            await client.ws.close()

    async def handle_client(self, ws: WebSocket) -> None:
        cid = uuid.uuid4().hex[:10]
        client = ClientConnection(id=cid, ws=ws)
        self.clients[cid] = client
        client.writer_task = asyncio.create_task(self._writer_loop(client))

        try:
            client.enqueue_json(
                {
                    "type": "welcome",
                    "client_id": cid,
                    "server_now_ms": self.now_ms(),
                    "state": self.get_state_dict(),
                }
            )
            while True:
                opcode, payload = await ws.receive()
                if opcode != 1 or not isinstance(payload, str):
                    continue
                try:
                    msg = json.loads(payload)
                except json.JSONDecodeError:
                    continue
                await self._handle_message(client, msg)
        except WebSocketClosed:
            pass
        finally:
            client.closed = True
            if client.writer_task:
                client.writer_task.cancel()
            was_speaker = client.role == "speaker"
            self.clients.pop(cid, None)
            if was_speaker:
                self.broadcast_speakers()

    async def _handle_message(self, client: ClientConnection, msg: dict[str, Any]) -> None:
        mtype = msg.get("type")

        # High-priority SNTP clock sync echo
        if mtype == "sync":
            t1 = self.now_ms()
            reply = {
                "type": "sync_ack",
                "id": msg.get("id"),
                "t0": msg.get("t0"),
                "t1": t1,
                "t2": self.now_ms(),
            }
            # Bypass queue slightly if possible? Queue prioritizes control messages cleanly.
            client.enqueue_json(reply)
            return

        if mtype == "hello":
            role = msg.get("role", "controller")
            client.role = "speaker" if role == "speaker" else "controller"
            if msg.get("name"):
                client.name = str(msg["name"]).strip()[:48] or client.name
            if msg.get("device_hint"):
                client.device_hint = str(msg["device_hint"]).strip()[:80]
            if client.role == "speaker":
                if "volume" in msg:
                    client.volume = max(0.0, min(1.5, float(msg["volume"])))
                if "delay_ms" in msg:
                    client.delay_ms = max(-500.0, min(500.0, float(msg["delay_ms"])))
                if msg.get("channel_mode") in ("stereo", "left", "right", "mono"):
                    client.channel_mode = msg["channel_mode"]
                if "output_sample_rate" in msg and msg["output_sample_rate"]:
                    client.output_sample_rate = int(msg["output_sample_rate"])
                client.enqueue_json(
                    {
                        "type": "speaker_config",
                        "config": client.to_public_dict(),
                    }
                )
            self.broadcast_speakers()
            client.enqueue_json({"type": "state", "state": self.get_state_dict()})
            return

        if mtype == "speaker_ready":
            client.audio_ready = bool(msg.get("ready", True))
            if msg.get("output_sample_rate"):
                client.output_sample_rate = int(msg["output_sample_rate"])
            self.broadcast_speakers()
            return

        if mtype == "metrics":
            if msg.get("rtt_ms") is not None:
                client.rtt_ms = float(msg["rtt_ms"])
            if msg.get("offset_ms") is not None:
                client.offset_ms = float(msg["offset_ms"])
            if msg.get("jitter_ms") is not None:
                client.jitter_ms = float(msg["jitter_ms"])
            if msg.get("buffer_ms") is not None:
                client.buffer_ms = float(msg["buffer_ms"])
            if msg.get("drift_ms") is not None:
                client.drift_ms = float(msg["drift_ms"])
            if msg.get("output_sample_rate") is not None:
                client.output_sample_rate = int(msg["output_sample_rate"])
            self.broadcast_speakers()
            return

        if mtype == "update_self":
            if "name" in msg:
                client.name = str(msg["name"]).strip()[:48] or client.name
            if "volume" in msg:
                client.volume = max(0.0, min(1.5, float(msg["volume"])))
            if "muted" in msg:
                client.muted = bool(msg["muted"])
            if "delay_ms" in msg:
                client.delay_ms = max(-500.0, min(500.0, float(msg["delay_ms"])))
            if msg.get("channel_mode") in ("stereo", "left", "right", "mono"):
                client.channel_mode = msg["channel_mode"]
            client.enqueue_json({"type": "speaker_config", "config": client.to_public_dict()})
            self.broadcast_speakers()
            return

        # Controller actions
        if mtype == "update_speaker":
            target = self.clients.get(str(msg.get("speaker_id", "")))
            if target and target.role == "speaker":
                if "name" in msg:
                    target.name = str(msg["name"]).strip()[:48] or target.name
                if "volume" in msg:
                    target.volume = max(0.0, min(1.5, float(msg["volume"])))
                if "muted" in msg:
                    target.muted = bool(msg["muted"])
                if "delay_ms" in msg:
                    target.delay_ms = max(-500.0, min(500.0, float(msg["delay_ms"])))
                if msg.get("channel_mode") in ("stereo", "left", "right", "mono"):
                    target.channel_mode = msg["channel_mode"]
                target.enqueue_json({"type": "speaker_config", "config": target.to_public_dict()})
                self.broadcast_speakers()
            return

        if mtype == "play":
            track_id = msg.get("track_id")
            pos = float(msg.get("position_sec", 0.0))
            if track_id is not None:
                await self.play_track(int(track_id), pos)
            else:
                await self.resume()
            return

        if mtype == "pause":
            await self.pause()
            return

        if mtype == "stop":
            await self.stop()
            return

        if mtype == "seek":
            await self.seek(float(msg.get("position_sec", 0.0)))
            return

        if mtype == "next":
            await self.next_track()
            return

        if mtype == "prev":
            await self.prev_track()
            return

        if mtype == "set_master_volume":
            self.master_volume = max(0.0, min(1.5, float(msg.get("volume", 1.0))))
            self.broadcast_playback()
            return

        if mtype == "set_repeat":
            mode = str(msg.get("mode", "all"))
            if mode in ("off", "one", "all"):
                self.repeat_mode = mode
                self.broadcast_playback()
            return

        if mtype == "set_tuning":
            if "lead_in_ms" in msg:
                self.lead_in_ms = max(250, min(3000, int(msg["lead_in_ms"])))
            if "buffer_ahead_ms" in msg:
                self.buffer_ahead_ms = max(600, min(5000, int(msg["buffer_ahead_ms"])))
            self.broadcast_playback()
            return

        if mtype == "queue_add":
            tid = int(msg.get("track_id", -1))
            if self.get_track(tid) is not None:
                self.queue.append(tid)
                self.broadcast_playback()
            return

        if mtype == "queue_remove":
            idx = int(msg.get("index", -1))
            if 0 <= idx < len(self.queue):
                self.queue.pop(idx)
                if idx < self.queue_index:
                    self.queue_index -= 1
                elif idx == self.queue_index and self.queue_index >= len(self.queue):
                    self.queue_index = len(self.queue) - 1
                self.broadcast_playback()
            return

        if mtype == "sync_pulse":
            await self.trigger_sync_pulse()
            return

        if mtype == "rescan":
            await self.rescan_library()
            return

    async def _cancel_stream(self) -> None:
        task = self._stream_task
        self._stream_task = None
        stream = self._active_stream
        self._active_stream = None
        if stream is not None:
            await stream.close()
        if task is not None and not task.done():
            task.cancel()
            try:
                await task
            except asyncio.CancelledError:
                pass
        for c in self.clients.values():
            c.clear_audio_queue()

    async def play_track(self, track_id: int, position_sec: float = 0.0) -> None:
        async with self._lock:
            track = self.get_track(track_id)
            if track is None:
                return
            await self._cancel_stream()
            self.current_track_id = track.id
            if track.id in self.queue:
                self.queue_index = self.queue.index(track.id)
            else:
                self.queue.append(track.id)
                self.queue_index = len(self.queue) - 1

            seek_sec = max(0.0, position_sec)
            if track.duration > 0:
                seek_sec = min(seek_sec, max(0.0, track.duration - 0.1))

            self.generation += 1
            gen = self.generation
            anchor_server_ms = self.now_ms() + self.lead_in_ms
            self.stream_origin_server_ms = anchor_server_ms - (seek_sec * 1000.0)
            self.paused_position_sec = seek_sec
            self.status = "playing"

            self.broadcast_playback()
            self._stream_task = asyncio.create_task(
                self._stream_loop(track, gen, seek_sec)
            )

    async def resume(self) -> None:
        if self.status == "playing":
            return
        if self.current_track_id is None:
            if self.tracks:
                await self.play_track(self.tracks[0].id, 0.0)
            return
        await self.play_track(self.current_track_id, self.paused_position_sec)

    async def pause(self) -> None:
        async with self._lock:
            if self.status != "playing":
                return
            self.paused_position_sec = self.current_position_sec()
            self.status = "paused"
            self.generation += 1
            await self._cancel_stream()
            self.broadcast_playback()

    async def stop(self) -> None:
        async with self._lock:
            self.status = "stopped"
            self.paused_position_sec = 0.0
            self.generation += 1
            await self._cancel_stream()
            self.broadcast_playback()

    async def seek(self, position_sec: float) -> None:
        track = self.get_track(self.current_track_id)
        if track is None:
            return
        clamped = max(0.0, position_sec)
        if track.duration > 0:
            clamped = min(clamped, max(0.0, track.duration - 0.1))
        if self.status == "playing":
            await self.play_track(track.id, clamped)
        else:
            self.paused_position_sec = clamped
            self.broadcast_playback()

    async def next_track(self) -> None:
        if not self.queue:
            return
        next_idx = self.queue_index + 1
        if next_idx >= len(self.queue):
            if self.repeat_mode == "all":
                next_idx = 0
            else:
                await self.stop()
                return
        self.queue_index = next_idx
        await self.play_track(self.queue[next_idx], 0.0)

    async def prev_track(self) -> None:
        if not self.queue:
            return
        if self.current_position_sec() > 3.0:
            await self.seek(0.0)
            return
        prev_idx = self.queue_index - 1
        if prev_idx < 0:
            prev_idx = len(self.queue) - 1 if self.repeat_mode == "all" else 0
        self.queue_index = prev_idx
        await self.play_track(self.queue[prev_idx], 0.0)

    async def trigger_sync_pulse(self) -> float:
        """Broadcast a one-shot synchronized alignment chime scheduled across all speakers."""
        sample_rate = 48000
        pcm = await asyncio.to_thread(generate_sync_pulse_pcm, sample_rate, 180)
        frame_count = len(pcm) // 6
        target_ms = self.now_ms() + 450.0
        self._pulse_seq += 1
        pulse_id = self._pulse_seq

        pkt = pack_audio_packet(
            track_id=0,
            generation=pulse_id,
            sample_rate=sample_rate,
            bits_per_sample=24,
            channels=2,
            start_frame=0,
            frame_count=frame_count,
            pcm_bytes=pcm,
            flags=FLAG_SYNC_PULSE,
        )
        self.broadcast_json(
            {
                "type": "sync_pulse_info",
                "pulse_id": pulse_id,
                "target_server_ms": target_ms,
                "sample_rate": sample_rate,
            }
        )
        for c in list(self.clients.values()):
            c.enqueue_audio(pkt)
        return target_ms

    async def _stream_loop(self, track: TrackInfo, generation: int, seek_sec: float) -> None:
        stream = PCMStream(track, seek_sec=seek_sec, chunk_ms=self.chunk_ms)
        self._active_stream = stream
        ended_naturally = False

        try:
            async for start_frame, frame_count, pcm_bytes in stream:
                if generation != self.generation or self.status != "playing":
                    return

                # Pace sending so clients always stay ~buffer_ahead_ms ahead of playback clock
                chunk_play_ms = self.stream_origin_server_ms + (
                    start_frame / track.sample_rate
                ) * 1000.0
                send_at_ms = chunk_play_ms - self.buffer_ahead_ms
                wait_ms = send_at_ms - self.now_ms()
                if wait_ms > 5.0:
                    await asyncio.sleep(wait_ms / 1000.0)

                if generation != self.generation or self.status != "playing":
                    return

                packet = pack_audio_packet(
                    track_id=track.id,
                    generation=generation,
                    sample_rate=track.sample_rate,
                    bits_per_sample=track.stream_bit_depth,
                    channels=track.channels,
                    start_frame=start_frame,
                    frame_count=frame_count,
                    pcm_bytes=pcm_bytes,
                )
                for client in list(self.clients.values()):
                    client.enqueue_audio(packet)

            if generation == self.generation and self.status == "playing":
                ended_naturally = True
        except asyncio.CancelledError:
            return
        finally:
            await stream.close()
            if self._active_stream is stream:
                self._active_stream = None

        if ended_naturally and generation == self.generation and self.status == "playing":
            # Wait until the final buffered audio finishes playing on speakers before advancing
            end_ms = self.stream_origin_server_ms + (track.duration * 1000.0 if track.duration > 0 else 0.0)
            remain_ms = end_ms - self.now_ms()
            if remain_ms > 0:
                try:
                    await asyncio.sleep(min(remain_ms / 1000.0 + 0.15, 10.0))
                except asyncio.CancelledError:
                    return
            if generation != self.generation or self.status != "playing":
                return
            if self.repeat_mode == "one":
                asyncio.create_task(self.play_track(track.id, 0.0))
            else:
                asyncio.create_task(self.next_track())

    async def shutdown(self) -> None:
        await self._cancel_stream()
        for client in list(self.clients.values()):
            client.closed = True
            if client.writer_task:
                client.writer_task.cancel()
            await client.ws.close()
        self.clients.clear()
