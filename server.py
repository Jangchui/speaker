#!/usr/bin/env python3
"""Zero-dependency HTTP + WebSocket server for Lossless Wi-Fi Multi-Room Speaker."""

from __future__ import annotations

import argparse
import asyncio
import json
import mimetypes
import signal
import socket
import ssl
import urllib.parse
from pathlib import Path
from typing import Optional

from audio import sanitize_filename
from hub import AudioHub
from ws import WebSocket, WebSocketProtocolError

BASE_DIR = Path(__file__).resolve().parent
WEB_DIR = BASE_DIR / "web"
MAX_UPLOAD_BYTES = 512 * 1024 * 1024  # 512 MiB per lossless track

MIME_TYPES = {
    ".html": "text/html; charset=utf-8",
    ".css": "text/css; charset=utf-8",
    ".js": "application/javascript; charset=utf-8",
    ".json": "application/json; charset=utf-8",
    ".svg": "image/svg+xml",
    ".png": "image/png",
    ".ico": "image/x-icon",
    ".webmanifest": "application/manifest+json",
}


def detect_lan_ip() -> str:
    """Best-effort local Wi-Fi/LAN IP detection without sending packets."""
    try:
        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        sock.connect(("10.255.255.255", 1))
        ip = sock.getsockname()[0]
        sock.close()
        return ip
    except OSError:
        return "127.0.0.1"


def detect_all_lan_ips() -> list[str]:
    """Return unique non-loopback IPv4 addresses so multi-NIC hosts show every LAN URL."""
    ips: list[str] = []
    primary = detect_lan_ip()
    if primary and primary != "127.0.0.1":
        ips.append(primary)
    try:
        for info in socket.getaddrinfo(socket.gethostname(), None, socket.AF_INET):
            ip = info[4][0]
            if ip and not ip.startswith("127.") and ip not in ips:
                ips.append(ip)
    except OSError:
        pass
    return ips or ["127.0.0.1"]


def parse_request_line_and_headers(raw_head: bytes) -> tuple[str, str, str, dict[str, str]]:
    text = raw_head.decode("iso-8859-1")
    lines = text.split("\r\n")
    parts = lines[0].split(" ")
    if len(parts) < 3:
        raise ValueError("Malformed HTTP request line")
    method, target, version = parts[0].upper(), parts[1], parts[2]
    headers: dict[str, str] = {}
    for line in lines[1:]:
        if not line or ":" not in line:
            continue
        k, v = line.split(":", 1)
        headers[k.strip().lower()] = v.strip()
    return method, target, version, headers


async def send_http_response(
    writer: asyncio.StreamWriter,
    status: str,
    body: bytes,
    content_type: str = "text/plain; charset=utf-8",
    extra_headers: Optional[dict[str, str]] = None,
) -> None:
    hdrs = [
        f"HTTP/1.1 {status}",
        f"Content-Type: {content_type}",
        f"Content-Length: {len(body)}",
        "Cache-Control: no-store" if content_type.startswith("application/json") else "Cache-Control: no-cache",
        "Connection: close",
    ]
    if extra_headers:
        for k, v in extra_headers.items():
            hdrs.append(f"{k}: {v}")
    writer.write(("\r\n".join(hdrs) + "\r\n\r\n").encode("ascii") + body)
    await writer.drain()


async def send_json(
    writer: asyncio.StreamWriter,
    data: dict | list,
    status: str = "200 OK",
) -> None:
    body = json.dumps(data).encode("utf-8")
    await send_http_response(writer, status, body, "application/json; charset=utf-8")


async def serve_file(writer: asyncio.StreamWriter, file_path: Path) -> None:
    if not file_path.is_file():
        await send_http_response(writer, "404 Not Found", b"Not Found")
        return
    ctype = MIME_TYPES.get(file_path.suffix.lower()) or mimetypes.guess_type(file_path.name)[0] or "application/octet-stream"
    data = await asyncio.to_thread(file_path.read_bytes)
    await send_http_response(writer, "200 OK", data, ctype)


class SpeakerServer:
    def __init__(self, hub: AudioHub, host: str, port: int, ssl_ctx: Optional[ssl.SSLContext] = None) -> None:
        self.hub = hub
        self.host = host
        self.port = port
        self.ssl_ctx = ssl_ctx
        self._server: Optional[asyncio.AbstractServer] = None

    async def handle_connection(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        peer = writer.get_extra_info("peername")
        remote = f"{peer[0]}:{peer[1]}" if isinstance(peer, tuple) else str(peer)

        try:
            try:
                raw_head = await asyncio.wait_for(reader.readuntil(b"\r\n\r\n"), timeout=10.0)
            except (asyncio.IncompleteReadError, asyncio.LimitOverrunError, asyncio.TimeoutError):
                return

            try:
                method, target, _version, headers = parse_request_line_and_headers(raw_head[:-4])
            except ValueError:
                await send_http_response(writer, "400 Bad Request", b"Bad Request")
                return

            parsed = urllib.parse.urlsplit(target)
            path = urllib.parse.unquote(parsed.path)

            # WebSocket upgrade
            if path == "/ws" and headers.get("upgrade", "").lower() == "websocket":
                ws = WebSocket(reader, writer, remote=remote)
                try:
                    await ws.accept_handshake(headers)
                except WebSocketProtocolError as exc:
                    await send_http_response(writer, "400 Bad Request", str(exc).encode("utf-8"))
                    return
                await self.hub.handle_client(ws)
                return

            # Static pages
            if method == "GET" and path in ("/", "/index.html"):
                await serve_file(writer, WEB_DIR / "index.html")
                return

            if method == "GET" and path in ("/speaker", "/speaker/", "/speaker.html"):
                await serve_file(writer, WEB_DIR / "speaker.html")
                return

            if method == "GET" and path.startswith("/static/"):
                rel = path[len("/static/"):]
                candidate = (WEB_DIR / rel).resolve()
                if not candidate.is_relative_to(WEB_DIR.resolve()):
                    await send_http_response(writer, "403 Forbidden", b"Forbidden")
                    return
                await serve_file(writer, candidate)
                return

            # REST API
            if method == "GET" and path == "/api/state":
                await send_json(writer, self.hub.get_state_dict())
                return

            if method == "GET" and path == "/api/library":
                await send_json(writer, {"library": [t.to_public_dict() for t in self.hub.tracks]})
                return

            if method == "POST" and path == "/api/library/rescan":
                tracks = await self.hub.rescan_library()
                await send_json(writer, {"library": [t.to_public_dict() for t in tracks]})
                return

            if method == "POST" and path == "/api/sync-pulse":
                target_ms = await self.hub.trigger_sync_pulse()
                await send_json(writer, {"ok": True, "target_server_ms": target_ms})
                return

            if method == "POST" and path == "/api/upload":
                await self._handle_upload(reader, writer, headers)
                return

            if method == "DELETE" and path.startswith("/api/library/"):
                try:
                    tid = int(path[len("/api/library/"):])
                except ValueError:
                    await send_json(writer, {"error": "Invalid track id"}, "400 Bad Request")
                    return
                ok = await self.hub.delete_track(tid)
                if ok:
                    await send_json(writer, {"ok": True})
                else:
                    await send_json(writer, {"error": "Track not found or cannot be deleted"}, "404 Not Found")
                return

            await send_http_response(writer, "404 Not Found", b"Not Found")
        except (ConnectionResetError, BrokenPipeError, OSError):
            pass
        finally:
            try:
                if not writer.is_closing():
                    writer.close()
                    await asyncio.wait_for(writer.wait_closed(), timeout=1.0)
            except Exception:
                pass

    async def _handle_upload(
        self,
        reader: asyncio.StreamReader,
        writer: asyncio.StreamWriter,
        headers: dict[str, str],
    ) -> None:
        raw_name = headers.get("x-filename", "")
        if raw_name:
            raw_name = urllib.parse.unquote(raw_name)
        try:
            safe_name = sanitize_filename(raw_name)
        except ValueError as exc:
            await send_json(writer, {"error": str(exc)}, "400 Bad Request")
            return

        try:
            content_length = int(headers.get("content-length", "0"))
        except ValueError:
            content_length = 0

        if content_length <= 0:
            await send_json(writer, {"error": "Empty upload"}, "400 Bad Request")
            return
        if content_length > MAX_UPLOAD_BYTES:
            await send_json(writer, {"error": "File exceeds 512 MB limit"}, "413 Payload Too Large")
            return

        self.hub.music_dir.mkdir(parents=True, exist_ok=True)
        dest = (self.hub.music_dir / safe_name).resolve()
        if not dest.is_relative_to(self.hub.music_dir.resolve()):
            await send_json(writer, {"error": "Invalid filename"}, "400 Bad Request")
            return

        tmp = dest.with_suffix(dest.suffix + ".part")
        remaining = content_length
        try:
            with tmp.open("wb") as fh:
                while remaining > 0:
                    chunk = await asyncio.wait_for(
                        reader.read(min(65536, remaining)), timeout=30.0
                    )
                    if not chunk:
                        raise ConnectionResetError("Upload interrupted")
                    fh.write(chunk)
                    remaining -= len(chunk)
            tmp.replace(dest)
        except Exception:
            if tmp.exists():
                tmp.unlink(missing_ok=True)
            await send_json(writer, {"error": "Upload failed"}, "500 Internal Server Error")
            return

        track = await self.hub.register_uploaded_file(dest)
        if track is None:
            dest.unlink(missing_ok=True)
            await send_json(writer, {"error": "Uploaded file is not a valid readable audio file"}, "400 Bad Request")
            return

        await send_json(writer, {"ok": True, "track": track.to_public_dict()}, "201 Created")

    async def start(self) -> None:
        self._server = await asyncio.start_server(
            self.handle_connection,
            host=self.host,
            port=self.port,
            ssl=self.ssl_ctx,
            limit=128 * 1024,
        )
        # Update actual bound port (useful when port=0 in tests)
        sockets = self._server.sockets
        if sockets:
            self.port = sockets[0].getsockname()[1]

    async def serve_forever(self) -> None:
        assert self._server is not None
        async with self._server:
            await self._server.serve_forever()

    async def stop(self) -> None:
        if self._server is not None:
            self._server.close()
            try:
                await asyncio.wait_for(self._server.wait_closed(), timeout=2.0)
            except Exception:
                pass
        await self.hub.shutdown()


def build_ssl_context(cert: Optional[str], key: Optional[str]) -> Optional[ssl.SSLContext]:
    if not cert or not key:
        return None
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.load_cert_chain(certfile=cert, keyfile=key)
    return ctx


async def main_async(args: argparse.Namespace) -> None:
    music_dir = Path(args.music_dir).expanduser().resolve()
    music_dir.mkdir(parents=True, exist_ok=True)

    ssl_ctx = build_ssl_context(args.ssl_cert, args.ssl_key)
    scheme = "https" if ssl_ctx else "http"
    all_ips = detect_all_lan_ips()
    lan_ip = all_ips[0]

    hub = AudioHub(
        music_dir=music_dir,
        chunk_ms=args.chunk_ms,
        buffer_ahead_ms=args.buffer_ms,
        lead_in_ms=args.lead_in_ms,
    )
    await hub.initialize()

    server = SpeakerServer(hub, args.host, args.port, ssl_ctx=ssl_ctx)
    await server.start()

    lan_info = {
        "scheme": scheme,
        "lan_ip": lan_ip,
        "all_lan_ips": all_ips,
        "port": server.port,
        "controller_url": f"{scheme}://{lan_ip}:{server.port}/",
        "speaker_url": f"{scheme}://{lan_ip}:{server.port}/speaker",
        "local_controller_url": f"{scheme}://127.0.0.1:{server.port}/",
        "music_dir": str(music_dir),
    }
    hub.set_lan_info(lan_info)

    print()
    print("  ╔══════════════════════════════════════════════════════╗")
    print("  ║       AirWave Lossless — Wi-Fi Multi-Room Audio      ║")
    print("  ╠══════════════════════════════════════════════════════╣")
    print(f"  ║  Controller : {lan_info['controller_url']:<38} ║")
    print(f"  ║  Speaker UI : {lan_info['speaker_url']:<38} ║")
    print(f"  ║  Local URL  : {lan_info['local_controller_url']:<38} ║")
    if len(all_ips) > 1:
        for alt_ip in all_ips[1:]:
            alt_url = f"{scheme}://{alt_ip}:{server.port}/"
            print(f"  ║  Alt IP     : {alt_url:<38} ║")
    print(f"  ║  Music dir  : {str(music_dir)[:38]:<38} ║")
    print(f"  ║  Tracks     : {len(hub.tracks):<38} ║")
    print("  ╚══════════════════════════════════════════════════════╝")
    print("  Open the Controller URL on your phone to control playback.")
    print("  Open the Speaker UI URL on any Wi-Fi device to use it as a speaker.")
    print("  Press Ctrl+C to stop.\n")

    stop_event = asyncio.Event()
    loop = asyncio.get_running_loop()
    for sig in (signal.SIGINT, signal.SIGTERM):
        try:
            loop.add_signal_handler(sig, stop_event.set)
        except NotImplementedError:
            pass

    serve_task = asyncio.create_task(server.serve_forever())
    await stop_event.wait()
    serve_task.cancel()
    await server.stop()


def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(
        description="Turn any Wi-Fi devices with a web browser into synchronized lossless speakers."
    )
    p.add_argument("--host", default="0.0.0.0", help="Bind address (default: 0.0.0.0)")
    p.add_argument("--port", type=int, default=8080, help="Port to listen on (default: 8080)")
    p.add_argument(
        "--music-dir",
        default=str(BASE_DIR / "music"),
        help="Directory containing local FLAC/WAV/ALAC files (default: ./music)",
    )
    p.add_argument("--chunk-ms", type=int, default=200, help="PCM packet duration in ms (default: 200)")
    p.add_argument("--buffer-ms", type=int, default=1800, help="Lookahead buffer sent to speakers in ms (default: 1800)")
    p.add_argument("--lead-in-ms", type=int, default=900, help="Start lead-in delay for tight sync in ms (default: 900)")
    p.add_argument("--ssl-cert", default=None, help="Optional TLS cert PEM for HTTPS/WSS")
    p.add_argument("--ssl-key", default=None, help="Optional TLS key PEM for HTTPS/WSS")
    return p.parse_args()


if __name__ == "__main__":
    try:
        asyncio.run(main_async(parse_args()))
    except KeyboardInterrupt:
        pass
