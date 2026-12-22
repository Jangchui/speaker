"""Audio track inspection, library scanning, lossless PCM streaming, and built-in test signals."""

from __future__ import annotations

import asyncio
import json
import math
import os
import re
import struct
from dataclasses import dataclass, asdict
from pathlib import Path
from typing import AsyncIterator, Optional

SUPPORTED_EXTENSIONS = {
    ".flac",
    ".wav",
    ".aiff",
    ".aif",
    ".alac",
    ".m4a",
    ".wv",
    ".ape",
    ".tta",
    ".ogg",
    ".opus",
    ".mp3",
    ".aac",
    ".wma",
}

LOSSLESS_CODECS = {
    "flac",
    "alac",
    "wavpack",
    "ape",
    "tta",
    "truehd",
    "mlp",
}


def _is_lossless_codec(codec: str) -> bool:
    c = (codec or "").lower()
    if c in LOSSLESS_CODECS:
        return True
    if c.startswith("pcm_"):
        return True
    return False


def _detect_bit_depth(stream: dict) -> int:
    for key in ("bits_per_raw_sample", "bits_per_sample"):
        val = stream.get(key)
        if val:
            try:
                bits = int(val)
                if bits > 0:
                    return bits
            except (TypeError, ValueError):
                pass
    fmt = (stream.get("sample_fmt") or "").lower()
    if fmt.startswith("s16") or fmt.startswith("u8"):
        return 16
    if fmt.startswith("s24") or fmt.startswith("s32") or fmt.startswith("flt") or fmt.startswith("dbl"):
        return 24
    return 16


def output_bit_depth(source_bits: int) -> int:
    """Choose lossless integer PCM transport bit depth (16 or 24)."""
    return 16 if source_bits <= 16 else 24


def format_sample_rate(sr: int) -> str:
    if sr % 1000 == 0:
        return f"{sr // 1000} kHz"
    return f"{sr / 1000:.1f} kHz"


def sanitize_filename(name: str) -> str:
    """Sanitize uploaded filename while keeping readable title and extension."""
    base = os.path.basename(name or "").strip()
    if not base:
        return "upload.flac"
    stem, ext = os.path.splitext(base)
    ext = ext.lower()
    if ext not in SUPPORTED_EXTENSIONS:
        raise ValueError(f"Unsupported audio format: {ext or '(none)'}")
    clean_stem = re.sub(r"[^A-Za-z0-9._\- ()]+", "_", stem).strip(" ._")
    if not clean_stem:
        clean_stem = "track"
    return f"{clean_stem[:120]}{ext}"


@dataclass
class TrackInfo:
    id: int
    title: str
    artist: str
    album: str
    filename: str
    duration: float
    codec: str
    sample_rate: int
    channels: int
    source_bit_depth: int
    stream_bit_depth: int
    bitrate_kbps: int
    size_bytes: int
    is_lossless: bool
    is_builtin: bool = False
    builtin_kind: str = ""
    path: Optional[str] = None

    @property
    def format_label(self) -> str:
        ch_label = "Mono" if self.channels == 1 else ("Stereo" if self.channels == 2 else f"{self.channels}ch")
        codec_label = self.codec.upper() if self.codec else "PCM"
        return f"{codec_label} · {self.stream_bit_depth}-bit / {format_sample_rate(self.sample_rate)} · {ch_label}"

    def to_public_dict(self) -> dict:
        data = asdict(self)
        data.pop("path", None)
        data["format_label"] = self.format_label
        return data


def builtin_tracks() -> list[TrackInfo]:
    """Built-in lossless 24-bit/48 kHz test tracks requiring zero external files."""
    return [
        TrackInfo(
            id=1,
            title="Sync Pulse & Stereo Check",
            artist="Built-in Reference Generator",
            album="Lossless Speaker Calibration",
            filename="builtin:sync-pulse",
            duration=60.0,
            codec="pcm_s24le",
            sample_rate=48000,
            channels=2,
            source_bit_depth=24,
            stream_bit_depth=24,
            bitrate_kbps=2304,
            size_bytes=0,
            is_lossless=True,
            is_builtin=True,
            builtin_kind="sync-pulse",
            path=None,
        ),
        TrackInfo(
            id=2,
            title="Warm Ambient Chords (24-bit Lossless)",
            artist="Built-in Reference Generator",
            album="Lossless Speaker Calibration",
            filename="builtin:ambient-chords",
            duration=90.0,
            codec="pcm_s24le",
            sample_rate=48000,
            channels=2,
            source_bit_depth=24,
            stream_bit_depth=24,
            bitrate_kbps=2304,
            size_bytes=0,
            is_lossless=True,
            is_builtin=True,
            builtin_kind="ambient-chords",
            path=None,
        ),
    ]


async def probe_audio_file(path: Path, track_id: int) -> Optional[TrackInfo]:
    """Inspect a local audio file with ffprobe and return TrackInfo."""
    if not path.is_file():
        return None
    if path.suffix.lower() not in SUPPORTED_EXTENSIONS:
        return None

    cmd = [
        "ffprobe",
        "-v",
        "quiet",
        "-print_format",
        "json",
        "-show_format",
        "-show_streams",
        "-select_streams",
        "a:0",
        str(path),
    ]
    try:
        proc = await asyncio.create_subprocess_exec(
            *cmd,
            stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.DEVNULL,
        )
        stdout, _ = await asyncio.wait_for(proc.communicate(), timeout=10.0)
    except (FileNotFoundError, asyncio.TimeoutError, OSError):
        return None

    if proc.returncode != 0 or not stdout:
        return None

    try:
        meta = json.loads(stdout.decode("utf-8", errors="replace"))
    except json.JSONDecodeError:
        return None

    streams = meta.get("streams") or []
    if not streams:
        return None

    stream = streams[0]
    fmt = meta.get("format") or {}
    tags = {}
    for src in (fmt.get("tags") or {}, stream.get("tags") or {}):
        for k, v in src.items():
            tags[k.lower()] = str(v).strip()

    codec = (stream.get("codec_name") or "").lower()
    sample_rate = int(stream.get("sample_rate") or 48000)
    src_channels = int(stream.get("channels") or 2)
    out_channels = 1 if src_channels == 1 else 2
    source_bits = _detect_bit_depth(stream)
    stream_bits = output_bit_depth(source_bits)

    try:
        duration = float(fmt.get("duration") or stream.get("duration") or 0.0)
    except (TypeError, ValueError):
        duration = 0.0

    try:
        bitrate_kbps = int(int(fmt.get("bit_rate") or stream.get("bit_rate") or 0) / 1000)
    except (TypeError, ValueError):
        bitrate_kbps = 0

    if bitrate_kbps == 0 and duration > 0:
        try:
            size_b = path.stat().st_size
            bitrate_kbps = int((size_b * 8) / duration / 1000)
        except OSError:
            pass

    size_bytes = path.stat().st_size
    title = tags.get("title") or path.stem
    artist = tags.get("artist") or tags.get("album_artist") or "Local Library"
    album = tags.get("album") or path.parent.name

    return TrackInfo(
        id=track_id,
        title=title,
        artist=artist,
        album=album,
        filename=path.name,
        duration=max(0.0, duration),
        codec=codec,
        sample_rate=sample_rate,
        channels=out_channels,
        source_bit_depth=source_bits,
        stream_bit_depth=stream_bits,
        bitrate_kbps=bitrate_kbps,
        size_bytes=size_bytes,
        is_lossless=_is_lossless_codec(codec),
        is_builtin=False,
        path=str(path),
    )


async def scan_music_directory(music_dir: Path) -> list[TrackInfo]:
    """Scan music_dir recursively for audio files, returning built-ins + discovered tracks."""
    tracks = builtin_tracks()
    next_id = len(tracks) + 1
    if not music_dir.exists():
        music_dir.mkdir(parents=True, exist_ok=True)
        return tracks

    candidates: list[Path] = []
    for root, dirs, files in os.walk(music_dir):
        dirs.sort()
        for fname in sorted(files):
            p = Path(root) / fname
            if p.suffix.lower() in SUPPORTED_EXTENSIONS:
                candidates.append(p)

    # Probe sequentially in small batches to keep CPU calm on large libraries
    for p in candidates:
        info = await probe_audio_file(p, next_id)
        if info is not None:
            tracks.append(info)
            next_id += 1
    return tracks


def _pack_s24le(sample_float: float) -> bytes:
    val = int(max(-1.0, min(0.99999988, sample_float)) * 8388608.0)
    if val < -8388608:
        val = -8388608
    elif val > 8388607:
        val = 8388607
    return struct.pack("<i", val)[:3]


def _render_builtin_chunk(kind: str, start_frame: int, frame_count: int, sample_rate: int) -> bytes:
    """Synthesize bit-clean 24-bit stereo PCM for built-in test tracks."""
    buf = bytearray(frame_count * 6)
    two_pi = 2.0 * math.pi
    pos = 0

    if kind == "sync-pulse":
        for i in range(frame_count):
            f = start_frame + i
            t = f / sample_rate
            beat_idx = int(t)
            bt = t - beat_idx
            is_downbeat = (beat_idx % 4) == 0

            # Crisp transient click for exact millisecond alignment across speakers
            if bt < 0.045:
                freq = 1760.0 if is_downbeat else 880.0
                env = math.exp(-bt * 95.0)
                amp = 0.65 if is_downbeat else 0.48
                sig = math.sin(two_pi * freq * bt) * env * amp
            else:
                sig = 0.0

            # Soft low stereo bed every bar so channel mapping is unmistakable
            phase = beat_idx % 4
            left = sig
            right = sig
            if phase == 1:  # Left-only pulse marker
                right = sig * 0.0
            elif phase == 2:  # Right-only pulse marker
                left = sig * 0.0

            if bt < 0.25:
                bed = math.sin(two_pi * 220.0 * t) * math.exp(-bt * 12.0) * 0.06
                left += bed
                right += bed

            lv = int(max(-8388608, min(8388607, int(left * 8388607))))
            rv = int(max(-8388608, min(8388607, int(right * 8388607))))
            buf[pos] = lv & 0xFF
            buf[pos + 1] = (lv >> 8) & 0xFF
            buf[pos + 2] = (lv >> 16) & 0xFF
            buf[pos + 3] = rv & 0xFF
            buf[pos + 4] = (rv >> 8) & 0xFF
            buf[pos + 5] = (rv >> 16) & 0xFF
            pos += 6
        return bytes(buf)

    # Warm ambient stereo chords (Fmaj7 -> Dm7 -> Bbmaj7 -> Csus4)
    chords = [
        (174.61, 220.00, 261.63, 329.63),
        (146.83, 174.61, 220.00, 261.63),
        (116.54, 174.61, 220.00, 293.66),
        (130.81, 174.61, 196.00, 261.63),
    ]
    bar_sec = 4.0
    for i in range(frame_count):
        f = start_frame + i
        t = f / sample_rate
        bar = int(t / bar_sec)
        bt = t - bar * bar_sec
        freqs = chords[bar % len(chords)]

        # Smooth fade-in and fade-out envelope per chord bar
        env = min(1.0, bt / 0.35) * min(1.0, max(0.0, (bar_sec - bt) / 0.45))
        env = env * (0.85 + 0.15 * math.sin(two_pi * 0.25 * t))

        l_acc = 0.0
        r_acc = 0.0
        for idx, fq in enumerate(freqs):
            detune = 0.45 if (idx % 2 == 0) else -0.45
            pan_l = 0.8 - 0.15 * idx
            pan_r = 0.35 + 0.15 * idx
            wave = math.sin(two_pi * fq * t) * 0.72 + math.sin(two_pi * (fq * 2.0) * t) * 0.18
            wave_r = math.sin(two_pi * (fq + detune) * t) * 0.72 + math.sin(two_pi * (fq * 2.0) * t) * 0.18
            l_acc += wave * pan_l
            r_acc += wave_r * pan_r

        # Gentle shimmer pulse every second for subtle sync check
        tick_t = t - int(t)
        tick = math.sin(two_pi * 523.25 * tick_t) * math.exp(-tick_t * 32.0) * 0.035 if tick_t < 0.08 else 0.0

        left = l_acc * 0.11 * env + tick
        right = r_acc * 0.11 * env + tick

        lv = int(max(-8388608, min(8388607, int(left * 8388607))))
        rv = int(max(-8388608, min(8388607, int(right * 8388607))))
        buf[pos] = lv & 0xFF
        buf[pos + 1] = (lv >> 8) & 0xFF
        buf[pos + 2] = (lv >> 16) & 0xFF
        buf[pos + 3] = rv & 0xFF
        buf[pos + 4] = (rv >> 8) & 0xFF
        buf[pos + 5] = (rv >> 16) & 0xFF
        pos += 6

    return bytes(buf)


def generate_sync_pulse_pcm(sample_rate: int = 48000, duration_ms: int = 180) -> bytes:
    """One-shot crisp alignment chime (24-bit stereo PCM) for manual speaker calibration."""
    frame_count = int(sample_rate * duration_ms / 1000)
    buf = bytearray(frame_count * 6)
    two_pi = 2.0 * math.pi
    pos = 0
    for i in range(frame_count):
        t = i / sample_rate
        env = math.exp(-t * 28.0)
        sig = (math.sin(two_pi * 1000.0 * t) * 0.7 + math.sin(two_pi * 2000.0 * t) * 0.25) * env * 0.65
        val = int(max(-8388608, min(8388607, int(sig * 8388607))))
        b0, b1, b2 = val & 0xFF, (val >> 8) & 0xFF, (val >> 16) & 0xFF
        buf[pos] = b0
        buf[pos + 1] = b1
        buf[pos + 2] = b2
        buf[pos + 3] = b0
        buf[pos + 4] = b1
        buf[pos + 5] = b2
        pos += 6
    return bytes(buf)


class PCMStream:
    """Yields fixed-size, frame-aligned lossless PCM chunks starting at seek_sec."""

    def __init__(self, track: TrackInfo, seek_sec: float = 0.0, chunk_ms: int = 200) -> None:
        self.track = track
        self.sample_rate = track.sample_rate
        self.channels = track.channels
        self.bits_per_sample = track.stream_bit_depth
        self.bytes_per_sample = self.bits_per_sample // 8
        self.bytes_per_frame = self.channels * self.bytes_per_sample
        self.frames_per_chunk = max(128, int(round(self.sample_rate * chunk_ms / 1000.0)))
        self.start_frame = max(0, int(round(seek_sec * self.sample_rate)))
        self.total_frames = (
            int(round(track.duration * self.sample_rate)) if track.duration > 0 else None
        )
        self._proc: Optional[asyncio.subprocess.Process] = None
        self._closed = False

    async def __aiter__(self) -> AsyncIterator[tuple[int, int, bytes]]:
        """Yields (start_frame, frame_count, pcm_bytes)."""
        if self.track.is_builtin:
            cur = self.start_frame
            limit = self.total_frames or (self.sample_rate * 60)
            while not self._closed and cur < limit:
                count = min(self.frames_per_chunk, limit - cur)
                pcm = await asyncio.to_thread(
                    _render_builtin_chunk,
                    self.track.builtin_kind,
                    cur,
                    count,
                    self.sample_rate,
                )
                yield cur, count, pcm
                cur += count
            return

        assert self.track.path is not None
        pcm_codec = "pcm_s16le" if self.bits_per_sample == 16 else "pcm_s24le"
        fmt = "s16le" if self.bits_per_sample == 16 else "s24le"
        seek_sec = self.start_frame / self.sample_rate

        cmd = ["ffmpeg", "-hide_banner", "-loglevel", "error", "-nostdin"]
        if seek_sec > 0.001:
            cmd.extend(["-ss", f"{seek_sec:.6f}"])
        cmd.extend(
            [
                "-i",
                self.track.path,
                "-vn",
                "-map",
                "0:a:0",
                "-ac",
                str(self.channels),
                "-ar",
                str(self.sample_rate),
                "-c:a",
                pcm_codec,
                "-f",
                fmt,
                "pipe:1",
            ]
        )

        self._proc = await asyncio.create_subprocess_exec(
            *cmd,
            stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.DEVNULL,
        )
        assert self._proc.stdout is not None

        chunk_bytes = self.frames_per_chunk * self.bytes_per_frame
        cur_frame = self.start_frame
        remainder = bytearray()

        try:
            while not self._closed:
                need = chunk_bytes - len(remainder)
                data = await self._proc.stdout.read(need)
                if not data:
                    break
                remainder.extend(data)
                if len(remainder) >= chunk_bytes:
                    out = bytes(remainder[:chunk_bytes])
                    del remainder[:chunk_bytes]
                    frames = len(out) // self.bytes_per_frame
                    yield cur_frame, frames, out
                    cur_frame += frames

            if not self._closed and remainder:
                usable = (len(remainder) // self.bytes_per_frame) * self.bytes_per_frame
                if usable > 0:
                    out = bytes(remainder[:usable])
                    frames = usable // self.bytes_per_frame
                    yield cur_frame, frames, out
        finally:
            await self.close()

    async def close(self) -> None:
        self._closed = True
        proc = self._proc
        self._proc = None
        if proc is not None and proc.returncode is None:
            try:
                proc.kill()
            except ProcessLookupError:
                pass
            try:
                await asyncio.wait_for(proc.wait(), timeout=2.0)
            except Exception:
                pass
