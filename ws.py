"""Minimal zero-dependency RFC 6455 WebSocket implementation on top of asyncio."""

from __future__ import annotations

import asyncio
import base64
import hashlib
import json
import struct
from typing import Any, Optional

WS_GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"

OPCODE_CONT = 0x0
OPCODE_TEXT = 0x1
OPCODE_BINARY = 0x2
OPCODE_CLOSE = 0x8
OPCODE_PING = 0x9
OPCODE_PONG = 0xA

MAX_MESSAGE_BYTES = 16 * 1024 * 1024  # 16 MiB safety cap


def compute_accept_key(client_key: str) -> str:
    digest = hashlib.sha1((client_key.strip() + WS_GUID).encode("ascii")).digest()
    return base64.b64encode(digest).decode("ascii")


def unmask_payload(data: bytes, mask: bytes) -> bytes:
    """Fast XOR unmasking using big-int arithmetic."""
    n = len(data)
    if n == 0:
        return b""
    repeated_mask = (mask * ((n // 4) + 1))[:n]
    return (
        int.from_bytes(data, "big") ^ int.from_bytes(repeated_mask, "big")
    ).to_bytes(n, "big")


def encode_frame(opcode: int, payload: bytes) -> bytes:
    """Encode an unmasked server-to-client WebSocket frame."""
    header = bytearray([0x80 | (opcode & 0x0F)])
    length = len(payload)
    if length < 126:
        header.append(length)
    elif length < 65536:
        header.append(126)
        header.extend(struct.pack("!H", length))
    else:
        header.append(127)
        header.extend(struct.pack("!Q", length))
    return bytes(header) + payload


class WebSocketClosed(Exception):
    """Raised when attempting to read from or write to a closed WebSocket."""


class WebSocketProtocolError(Exception):
    """Raised on malformed WebSocket frames."""


class WebSocket:
    """Async server-side WebSocket connection."""

    def __init__(
        self,
        reader: asyncio.StreamReader,
        writer: asyncio.StreamWriter,
        remote: str = "",
    ) -> None:
        self._reader = reader
        self._writer = writer
        self._write_lock = asyncio.Lock()
        self.remote = remote
        self.closed = False
        self.close_code: Optional[int] = None

    async def accept_handshake(self, headers: dict[str, str]) -> None:
        key = headers.get("sec-websocket-key")
        if not key:
            raise WebSocketProtocolError("Missing Sec-WebSocket-Key header")
        accept = compute_accept_key(key)
        response = (
            "HTTP/1.1 101 Switching Protocols\r\n"
            "Upgrade: websocket\r\n"
            "Connection: Upgrade\r\n"
            f"Sec-WebSocket-Accept: {accept}\r\n"
            "\r\n"
        )
        self._writer.write(response.encode("ascii"))
        await self._writer.drain()

    async def _read_frame(self) -> tuple[bool, int, bytes]:
        try:
            head = await self._reader.readexactly(2)
        except (asyncio.IncompleteReadError, ConnectionResetError, OSError) as exc:
            self.closed = True
            raise WebSocketClosed() from exc

        b0, b1 = head[0], head[1]
        fin = bool(b0 & 0x80)
        opcode = b0 & 0x0F
        masked = bool(b1 & 0x80)
        length = b1 & 0x7F

        if not masked:
            raise WebSocketProtocolError("Client frames must be masked")

        try:
            if length == 126:
                ext = await self._reader.readexactly(2)
                length = struct.unpack("!H", ext)[0]
            elif length == 127:
                ext = await self._reader.readexactly(8)
                length = struct.unpack("!Q", ext)[0]

            if length > MAX_MESSAGE_BYTES:
                raise WebSocketProtocolError("Frame exceeds maximum allowed size")

            mask = await self._reader.readexactly(4)
            payload = await self._reader.readexactly(length) if length else b""
        except (asyncio.IncompleteReadError, ConnectionResetError, OSError) as exc:
            self.closed = True
            raise WebSocketClosed() from exc

        return fin, opcode, unmask_payload(payload, mask)

    async def receive(self) -> tuple[int, bytes | str]:
        """Receive the next complete data message (text or binary).

        Control frames (ping, pong, close) are handled transparently.
        """
        frag_opcode: Optional[int] = None
        frag_buf = bytearray()

        while True:
            fin, opcode, payload = await self._read_frame()

            if opcode == OPCODE_CLOSE:
                if len(payload) >= 2:
                    self.close_code = struct.unpack("!H", payload[:2])[0]
                if not self.closed:
                    await self.close(self.close_code or 1000)
                raise WebSocketClosed()

            if opcode == OPCODE_PING:
                await self._send_raw(OPCODE_PONG, payload[:125])
                continue

            if opcode == OPCODE_PONG:
                continue

            if opcode == OPCODE_CONT:
                if frag_opcode is None:
                    raise WebSocketProtocolError("Unexpected continuation frame")
                frag_buf.extend(payload)
                if len(frag_buf) > MAX_MESSAGE_BYTES:
                    raise WebSocketProtocolError("Fragmented message too large")
                if fin:
                    data = bytes(frag_buf)
                    op = frag_opcode
                    frag_opcode = None
                    frag_buf.clear()
                    if op == OPCODE_TEXT:
                        return op, data.decode("utf-8", errors="replace")
                    return op, data
                continue

            if opcode not in (OPCODE_TEXT, OPCODE_BINARY):
                raise WebSocketProtocolError(f"Unsupported opcode: {opcode}")

            if fin:
                if opcode == OPCODE_TEXT:
                    return opcode, payload.decode("utf-8", errors="replace")
                return opcode, payload

            frag_opcode = opcode
            frag_buf = bytearray(payload)

    async def _send_raw(self, opcode: int, payload: bytes) -> None:
        if self.closed:
            raise WebSocketClosed()
        frame = encode_frame(opcode, payload)
        async with self._write_lock:
            if self.closed:
                raise WebSocketClosed()
            try:
                self._writer.write(frame)
                await asyncio.wait_for(self._writer.drain(), timeout=5.0)
            except (
                asyncio.TimeoutError,
                ConnectionResetError,
                BrokenPipeError,
                OSError,
            ) as exc:
                self.closed = True
                raise WebSocketClosed() from exc

    async def send_text(self, text: str) -> None:
        await self._send_raw(OPCODE_TEXT, text.encode("utf-8"))

    async def send_json(self, obj: Any) -> None:
        await self.send_text(json.dumps(obj, separators=(",", ":")))

    async def send_bytes(self, data: bytes) -> None:
        await self._send_raw(OPCODE_BINARY, data)

    async def close(self, code: int = 1000, reason: str = "") -> None:
        if self.closed:
            return
        self.closed = True
        payload = struct.pack("!H", code) + reason.encode("utf-8")[:123]
        try:
            async with self._write_lock:
                self._writer.write(encode_frame(OPCODE_CLOSE, payload))
                await asyncio.wait_for(self._writer.drain(), timeout=1.0)
        except Exception:
            pass
        try:
            self._writer.close()
            await asyncio.wait_for(self._writer.wait_closed(), timeout=1.0)
        except Exception:
            pass
