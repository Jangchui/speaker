#!/usr/bin/env python3
"""AirWave Wireless Speaker — Native Windows GUI receiver for Android lossless Wi-Fi audio.

Uses Python's built-in tkinter (zero pip dependencies) and automates ADB Wireless
Debugging + scrcpy uncompressed PCM / FLAC streaming so your Windows laptop acts
as a lossless wireless speaker for any app on your Android phone.
"""

from __future__ import annotations

import datetime
import json
import os
import queue
import re
import shutil
import subprocess
import sys
import threading
import time
from dataclasses import dataclass, asdict
from pathlib import Path
from typing import Optional

APP_DIR = Path(__file__).resolve().parent
CONFIG_PATH = APP_DIR / "config.json"
RECORDINGS_DIR = APP_DIR / "recordings"

# Hide console flashes when spawning adb/scrcpy/winget on Windows
SUBPROCESS_FLAGS = getattr(subprocess, "CREATE_NO_WINDOW", 0)

CODEC_CHOICES = [
    ("raw", "RAW PCM — Uncompressed Lossless (16-bit LE)"),
    ("flac", "FLAC — Compressed Lossless"),
    ("opus", "Opus — Low-Latency (Lossy Fallback)"),
]

SOURCE_CHOICES = [
    ("output", "All Phone Audio (mutes phone)"),
    ("playback", "Media Playback (Android 13+)"),
    ("mic", "Microphone"),
]

# Pure-logic helpers (imported and unit-tested directly on Linux/Windows)


@dataclass
class AppConfig:
    phone_addr: str = ""
    codec: str = "raw"
    audio_source: str = "output"
    buffer_ms: int = 200
    keep_phone_audio: bool = False
    record_audio: bool = False
    auto_reconnect: bool = True

    @classmethod
    def load(cls, path: Path = CONFIG_PATH) -> "AppConfig":
        if not path.is_file():
            return cls()
        try:
            data = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            return cls()
        return cls(
            phone_addr=str(data.get("phone_addr", "")).strip(),
            codec=data.get("codec", "raw") if data.get("codec") in ("raw", "flac", "opus") else "raw",
            audio_source=(
                data.get("audio_source", "output")
                if data.get("audio_source") in ("output", "playback", "mic")
                else "output"
            ),
            buffer_ms=max(50, min(600, int(data.get("buffer_ms", 200)))),
            keep_phone_audio=bool(data.get("keep_phone_audio", False)),
            record_audio=bool(data.get("record_audio", False)),
            auto_reconnect=bool(data.get("auto_reconnect", True)),
        )

    def save(self, path: Path = CONFIG_PATH) -> None:
        try:
            path.write_text(json.dumps(asdict(self), indent=2), encoding="utf-8")
        except OSError:
            pass


def parse_mdns_services(output: str) -> dict[str, list[dict[str, str]]]:
    """Parse `adb mdns services` output into pairing & connect endpoints."""
    result: dict[str, list[dict[str, str]]] = {"pairing": [], "connect": []}
    for raw in (output or "").splitlines():
        line = raw.strip()
        if not line or line.lower().startswith("list of discovered"):
            continue
        match = re.search(
            r"^(?P<name>\S+)\s+(?P<svc>_adb-tls-(?:pairing|connect)\._tcp\.?)\s+(?P<addr>\d+\.\d+\.\d+\.\d+:\d+)",
            line,
        )
        if not match:
            continue
        kind = "pairing" if "pairing" in match.group("svc") else "connect"
        entry = {
            "name": match.group("name"),
            "service": match.group("svc"),
            "addr": match.group("addr"),
        }
        if entry["addr"] not in {x["addr"] for x in result[kind]}:
            result[kind].append(entry)
    return result


def parse_adb_devices(output: str) -> list[dict[str, str]]:
    """Parse `adb devices` output into a list of connected devices."""
    devices: list[dict[str, str]] = []
    for raw in (output or "").splitlines():
        line = raw.strip()
        if not line or line.lower().startswith("list of devices") or line.startswith("*"):
            continue
        parts = line.split()
        if len(parts) >= 2:
            serial, state = parts[0], parts[1]
            devices.append({"serial": serial, "state": state})
    return devices


def recording_extension(codec: str) -> str:
    if codec == "raw":
        return ".wav"
    if codec == "flac":
        return ".flac"
    return ".opus"


def build_scrcpy_command(
    scrcpy_bin: str,
    serial: Optional[str],
    codec: str = "raw",
    audio_source: str = "output",
    buffer_ms: int = 200,
    keep_phone_audio: bool = False,
    record_path: Optional[Path] = None,
) -> list[str]:
    """Build exact scrcpy 3.x command line for lossless audio-only streaming."""
    cmd = [
        scrcpy_bin,
        "--no-video",
        "--require-audio",
        f"--audio-codec={codec}",
        f"--audio-buffer={max(50, min(600, int(buffer_ms)))}",
    ]
    if serial:
        cmd.extend(["-s", serial])
    if keep_phone_audio:
        # --audio-dup implies --audio-source=playback (Android 13+)
        cmd.append("--audio-dup")
    elif audio_source in ("output", "playback", "mic"):
        cmd.append(f"--audio-source={audio_source}")
    if record_path is not None:
        cmd.append(f"--record={str(record_path)}")
    return cmd


def find_tool(name: str) -> Optional[str]:
    """Locate adb or scrcpy in PATH or common Windows winget/local install locations."""
    found = shutil.which(name)
    if found:
        return found

    if os.name == "nt":
        local_app = Path(os.environ.get("LOCALAPPDATA", ""))
        candidates = [
            local_app / "Microsoft" / "WinGet" / "Links" / f"{name}.exe",
            APP_DIR / "bin" / f"{name}.exe",
        ]
        # Scan WinGet Packages for Genymobile.scrcpy folder
        pkgs = local_app / "Microsoft" / "WinGet" / "Packages"
        if pkgs.is_dir():
            for p in pkgs.glob(f"Genymobile.scrcpy*/**/{name}.exe"):
                candidates.append(p)
        for c in candidates:
            if c.is_file():
                return str(c)
    return None


def validate_endpoint(addr: str) -> bool:
    return bool(re.fullmatch(r"\d{1,3}(?:\.\d{1,3}){3}:\d{1,5}", (addr or "").strip()))


# ==============================================================================
# Native Dark-Theme Tkinter GUI
# ==============================================================================

BG = "#0c1017"
CARD = "#141b26"
CARD_ALT = "#1a2332"
BORDER = "#243044"
TEXT = "#f1f5f9"
TEXT_DIM = "#94a3b8"
TEXT_FAINT = "#64748b"
EMERALD = "#10b981"
EMERALD_DARK = "#064e3b"
CYAN = "#38bdf8"
AMBER = "#f59e0b"
ROSE = "#f43f5e"


class LosslessSpeakerGUI:
    def __init__(self, root) -> None:
        import tkinter as tk
        from tkinter import messagebox, scrolledtext, ttk

        self.tk = tk
        self.ttk = ttk
        self.messagebox = messagebox
        self.scrolledtext = scrolledtext
        self.root = root

        self.config = AppConfig.load()
        self.adb_bin: Optional[str] = None
        self.scrcpy_bin: Optional[str] = None
        self.stream_proc: Optional[subprocess.Popen] = None
        self.running_stream = False
        self.user_stopped = False
        self.active_serial: Optional[str] = None
        self.log_queue: queue.Queue[tuple[str, str]] = queue.Queue()
        self.mdns_connect_addrs: list[str] = []
        self.mdns_pairing_addrs: list[str] = []

        self._configure_window()
        self._build_ui()
        self._refresh_tools()
        self._poll_events()

        # Automatically scan for Android phones shortly after launch
        self.root.after(450, self.scan_devices)

    def _configure_window(self) -> None:
        self.root.title("AirWave Wireless Speaker — Android Lossless Wi-Fi Receiver")
        self.root.geometry("680x760")
        self.root.minsize(600, 680)
        self.root.configure(bg=BG)
        self.root.protocol("WM_DELETE_WINDOW", self._on_close)

        style = self.ttk.Style(self.root)
        try:
            style.theme_use("clam")
        except Exception:
            pass
        style.configure("TCombobox", fieldbackground=CARD_ALT, background=CARD_ALT, foreground=TEXT)
        style.map("TCombobox", fieldbackground=[("readonly", CARD_ALT)], foreground=[("readonly", TEXT)])
        style.configure("Horizontal.TScale", background=CARD, troughcolor=CARD_ALT)

    def _make_card(self, parent, title: str, right_widget_factory=None):
        tk = self.tk
        outer = tk.Frame(parent, bg=CARD, highlightbackground=BORDER, highlightthickness=1)
        outer.pack(fill="x", padx=18, pady=(0, 12))

        header = tk.Frame(outer, bg=CARD)
        header.pack(fill="x", padx=14, pady=(10, 6))
        tk.Label(
            header,
            text=title,
            bg=CARD,
            fg=TEXT,
            font=("Segoe UI Semibold", 10),
        ).pack(side="left")
        if right_widget_factory is not None:
            w = right_widget_factory(header)
            w.pack(side="right")

        sep = tk.Frame(outer, bg=BORDER, height=1)
        sep.pack(fill="x", padx=0)

        body = tk.Frame(outer, bg=CARD)
        body.pack(fill="x", padx=14, pady=12)
        return body

    def _btn(self, parent, text: str, command, bg=CARD_ALT, fg=TEXT, active_bg="#243247", font=("Segoe UI Semibold", 9), padx=12, pady=6):
        tk = self.tk
        return tk.Button(
            parent,
            text=text,
            command=command,
            bg=bg,
            fg=fg,
            activebackground=active_bg,
            activeforeground=fg,
            relief="flat",
            bd=0,
            cursor="hand2",
            font=font,
            padx=padx,
            pady=pady,
            highlightbackground=BORDER,
            highlightthickness=1,
        )

    def _build_ui(self) -> None:
        tk = self.tk
        ttk = self.ttk

        # Top header
        top = tk.Frame(self.root, bg=BG)
        top.pack(fill="x", padx=18, pady=(14, 10))

        left = tk.Frame(top, bg=BG)
        left.pack(side="left")
        tk.Label(
            left,
            text="AirWave Wireless Speaker",
            bg=BG,
            fg=TEXT,
            font=("Segoe UI Bold", 16),
        ).pack(anchor="w")
        tk.Label(
            left,
            text="Stream any Android app losslessly to this Windows laptop over Wi-Fi",
            bg=BG,
            fg=TEXT_DIM,
            font=("Segoe UI", 9),
        ).pack(anchor="w")

        self.status_badge = tk.Label(
            top,
            text="  IDLE  ",
            bg=CARD_ALT,
            fg=TEXT_DIM,
            font=("Segoe UI Bold", 9),
            padx=8,
            pady=4,
            highlightbackground=BORDER,
            highlightthickness=1,
        )
        self.status_badge.pack(side="right", pady=6)

        # Tool status banner (only shown visibly when scrcpy/adb missing)
        self.tool_banner = tk.Frame(self.root, bg="#3b2608", highlightbackground=AMBER, highlightthickness=1)
        self.tool_label = tk.Label(
            self.tool_banner,
            text="scrcpy / adb not found yet.",
            bg="#3b2608",
            fg="#fde68a",
            font=("Segoe UI", 9),
        )
        self.tool_label.pack(side="left", padx=12, pady=8)
        self.install_btn = self._btn(
            self.tool_banner,
            "One-Click Install (winget)",
            self.install_scrcpy,
            bg=AMBER,
            fg="#1c1202",
            active_bg="#fbbf24",
        )
        self.install_btn.pack(side="right", padx=10, pady=6)

        # 1. Big Speaker Action Card
        hero = tk.Frame(self.root, bg=CARD, highlightbackground=BORDER, highlightthickness=1)
        self.hero_frame = hero
        hero.pack(fill="x", padx=18, pady=(0, 12))

        hero_inner = tk.Frame(hero, bg=CARD)
        hero_inner.pack(fill="x", padx=16, pady=14)

        info_col = tk.Frame(hero_inner, bg=CARD)
        info_col.pack(side="left", fill="x", expand=True)

        self.hero_title = tk.Label(
            info_col,
            text="Ready to Connect",
            bg=CARD,
            fg=TEXT,
            font=("Segoe UI Bold", 13),
        )
        self.hero_title.pack(anchor="w")

        self.hero_sub = tk.Label(
            info_col,
            text="Turn on Wireless Debugging on your phone, then click Start Speaker",
            bg=CARD,
            fg=TEXT_DIM,
            font=("Segoe UI", 9),
        )
        self.hero_sub.pack(anchor="w", pady=(2, 0))

        self.codec_pill = tk.Label(
            info_col,
            text="LOSSLESS RAW 16-BIT PCM  ·  200 ms BUFFER",
            bg=EMERALD_DARK,
            fg="#6ee7b7",
            font=("Consolas Bold", 8),
            padx=8,
            pady=3,
        )
        self.codec_pill.pack(anchor="w", pady=(8, 0))

        self.power_btn = tk.Button(
            hero_inner,
            text="▶  Start Speaker",
            command=self.toggle_speaker,
            bg=EMERALD,
            fg="#031a12",
            activebackground="#34d399",
            activeforeground="#031a12",
            relief="flat",
            bd=0,
            cursor="hand2",
            font=("Segoe UI Bold", 11),
            padx=20,
            pady=13,
        )
        self.power_btn.pack(side="right", padx=(14, 0))

        # 2. Phone Connection Card
        conn_body = self._make_card(
            self.root,
            "1. Connect Android Phone over Wi-Fi",
            right_widget_factory=lambda p: self._btn(p, "⟳  Auto-Detect Phone", self.scan_devices, padx=10, pady=3),
        )

        row_addr = tk.Frame(conn_body, bg=CARD)
        row_addr.pack(fill="x")
        tk.Label(row_addr, text="Connect IP:Port", bg=CARD, fg=TEXT_DIM, font=("Segoe UI", 9), width=14, anchor="w").pack(side="left")

        self.phone_var = tk.StringVar(value=self.config.phone_addr)
        self.phone_combo = ttk.Combobox(row_addr, textvariable=self.phone_var, font=("Consolas", 10))
        self.phone_combo.pack(side="left", fill="x", expand=True, padx=(4, 8))

        self._btn(row_addr, "Connect ADB", self.connect_phone, bg="#0c2d42", fg=CYAN, active_bg="#12405e").pack(side="right")

        self.discovered_label = tk.Label(
            conn_body,
            text="Waiting for scan… (Make sure phone & laptop are on the same Wi-Fi)",
            bg=CARD,
            fg=TEXT_FAINT,
            font=("Segoe UI", 8),
        )
        self.discovered_label.pack(anchor="w", pady=(6, 0))

        # 3. One-Time Pairing Card
        pair_body = self._make_card(
            self.root,
            "2. First-Time Pairing (Wireless Debugging → Pair with Pairing Code)",
        )
        pair_row = tk.Frame(pair_body, bg=CARD)
        pair_row.pack(fill="x")

        tk.Label(pair_row, text="Pairing IP:Port", bg=CARD, fg=TEXT_DIM, font=("Segoe UI", 9)).pack(side="left")
        self.pair_addr_var = tk.StringVar()
        self.pair_addr_entry = tk.Entry(
            pair_row,
            textvariable=self.pair_addr_var,
            bg=CARD_ALT,
            fg=TEXT,
            insertbackground=TEXT,
            relief="flat",
            font=("Consolas", 10),
            width=22,
            highlightbackground=BORDER,
            highlightthickness=1,
        )
        self.pair_addr_entry.pack(side="left", padx=(6, 12), ipady=4)

        tk.Label(pair_row, text="6-Digit Code", bg=CARD, fg=TEXT_DIM, font=("Segoe UI", 9)).pack(side="left")
        self.pair_code_var = tk.StringVar()
        self.pair_code_entry = tk.Entry(
            pair_row,
            textvariable=self.pair_code_var,
            bg=CARD_ALT,
            fg=TEXT,
            insertbackground=TEXT,
            relief="flat",
            font=("Consolas Bold", 10),
            width=9,
            highlightbackground=BORDER,
            highlightthickness=1,
        )
        self.pair_code_entry.pack(side="left", padx=(6, 10), ipady=4)

        self._btn(pair_row, "Pair Phone", self.pair_phone, bg=EMERALD_DARK, fg="#6ee7b7", active_bg="#065f46").pack(side="right")

        tk.Label(
            pair_body,
            text="On phone: Settings → Developer options → Wireless debugging → Pair device with pairing code.",
            bg=CARD,
            fg=TEXT_FAINT,
            font=("Segoe UI", 8),
        ).pack(anchor="w", pady=(6, 0))

        # 4. Audio Quality & Buffer Card
        audio_body = self._make_card(self.root, "3. Lossless Audio Settings")

        r1 = tk.Frame(audio_body, bg=CARD)
        r1.pack(fill="x", pady=(0, 8))
        tk.Label(r1, text="Audio Codec", bg=CARD, fg=TEXT_DIM, font=("Segoe UI", 9), width=14, anchor="w").pack(side="left")
        self.codec_var = tk.StringVar(value=dict(CODEC_CHOICES).get(self.config.codec, CODEC_CHOICES[0][1]))
        self.codec_combo = ttk.Combobox(
            r1,
            textvariable=self.codec_var,
            values=[label for _, label in CODEC_CHOICES],
            state="readonly",
            font=("Segoe UI", 9),
        )
        self.codec_combo.pack(side="left", fill="x", expand=True)
        self.codec_combo.bind("<<ComboboxSelected>>", lambda _e: self._on_setting_changed())

        r2 = tk.Frame(audio_body, bg=CARD)
        r2.pack(fill="x", pady=(0, 8))
        tk.Label(r2, text="Audio Source", bg=CARD, fg=TEXT_DIM, font=("Segoe UI", 9), width=14, anchor="w").pack(side="left")
        self.source_var = tk.StringVar(value=dict(SOURCE_CHOICES).get(self.config.audio_source, SOURCE_CHOICES[0][1]))
        self.source_combo = ttk.Combobox(
            r2,
            textvariable=self.source_var,
            values=[label for _, label in SOURCE_CHOICES],
            state="readonly",
            font=("Segoe UI", 9),
        )
        self.source_combo.pack(side="left", fill="x", expand=True)
        self.source_combo.bind("<<ComboboxSelected>>", lambda _e: self._on_setting_changed())

        r3 = tk.Frame(audio_body, bg=CARD)
        r3.pack(fill="x", pady=(0, 6))
        tk.Label(r3, text="Wi-Fi Buffer", bg=CARD, fg=TEXT_DIM, font=("Segoe UI", 9), width=14, anchor="w").pack(side="left")
        self.buffer_var = tk.IntVar(value=self.config.buffer_ms)
        self.buffer_scale = ttk.Scale(
            r3,
            from_=50,
            to=500,
            orient="horizontal",
            variable=self.buffer_var,
            command=lambda _v: self._on_buffer_drag(),
        )
        self.buffer_scale.pack(side="left", fill="x", expand=True, padx=(0, 10))
        self.buffer_val_label = tk.Label(
            r3,
            text=f"{self.config.buffer_ms} ms",
            bg=CARD,
            fg=TEXT,
            font=("Consolas Bold", 9),
            width=7,
            anchor="e",
        )
        self.buffer_val_label.pack(side="right")

        chk_row = tk.Frame(audio_body, bg=CARD)
        chk_row.pack(fill="x", pady=(6, 0))

        self.dup_var = tk.BooleanVar(value=self.config.keep_phone_audio)
        self.rec_var = tk.BooleanVar(value=self.config.record_audio)
        self.reconn_var = tk.BooleanVar(value=self.config.auto_reconnect)

        for var, label in (
            (self.dup_var, "Keep phone speaker on (Android 13+)"),
            (self.rec_var, "Record to file"),
            (self.reconn_var, "Auto-reconnect on Wi-Fi drop"),
        ):
            tk.Checkbutton(
                chk_row,
                text=label,
                variable=var,
                command=self._on_setting_changed,
                bg=CARD,
                fg=TEXT_DIM,
                selectcolor=CARD_ALT,
                activebackground=CARD,
                activeforeground=TEXT,
                font=("Segoe UI", 8),
            ).pack(side="left", padx=(0, 12))

        # 5. Live Log Console
        log_body = self._make_card(
            self.root,
            "Activity Log",
            right_widget_factory=lambda p: self._btn(p, "Clear", self._clear_log, padx=8, pady=2),
        )
        self.log_box = self.scrolledtext.ScrolledText(
            log_body,
            height=9,
            bg="#090d13",
            fg="#cbd5e1",
            insertbackground=TEXT,
            relief="flat",
            font=("Consolas", 8),
            state="disabled",
        )
        self.log_box.pack(fill="both", expand=True)

        self._on_setting_changed(save=False)

    # ---- Helpers ----

    def _selected_codec(self) -> str:
        label = self.codec_var.get()
        for code, lbl in CODEC_CHOICES:
            if lbl == label:
                return code
        return "raw"

    def _selected_source(self) -> str:
        label = self.source_var.get()
        for code, lbl in SOURCE_CHOICES:
            if lbl == label:
                return code
        return "output"

    def _on_buffer_drag(self) -> None:
        val = int(round(self.buffer_var.get() / 10) * 10)
        self.buffer_val_label.config(text=f"{val} ms")
        self._update_pill()

    def _on_setting_changed(self, save: bool = True) -> None:
        self._update_pill()
        if save:
            self._save_config()

    def _update_pill(self) -> None:
        codec = self._selected_codec()
        buf = int(round(self.buffer_var.get() / 10) * 10)
        if codec == "raw":
            self.codec_pill.config(
                text=f"LOSSLESS RAW 16-BIT PCM  ·  {buf} ms BUFFER",
                bg=EMERALD_DARK,
                fg="#6ee7b7",
            )
        elif codec == "flac":
            self.codec_pill.config(
                text=f"LOSSLESS FLAC  ·  {buf} ms BUFFER",
                bg=EMERALD_DARK,
                fg="#6ee7b7",
            )
        else:
            self.codec_pill.config(
                text=f"OPUS LOW-LATENCY  ·  {buf} ms BUFFER",
                bg="#3b2608",
                fg="#fcd34d",
            )

    def _save_config(self) -> None:
        self.config.phone_addr = self.phone_var.get().strip()
        self.config.codec = self._selected_codec()
        self.config.audio_source = self._selected_source()
        self.config.buffer_ms = int(round(self.buffer_var.get() / 10) * 10)
        self.config.keep_phone_audio = bool(self.dup_var.get())
        self.config.record_audio = bool(self.rec_var.get())
        self.config.auto_reconnect = bool(self.reconn_var.get())
        self.config.save()

    def _log(self, msg: str) -> None:
        ts = datetime.datetime.now().strftime("%H:%M:%S")
        self.log_queue.put(("log", f"[{ts}] {msg}"))

    def _clear_log(self) -> None:
        self.log_box.config(state="normal")
        self.log_box.delete("1.0", "end")
        self.log_box.config(state="disabled")

    def _set_status(self, state: str, subtitle: str = "") -> None:
        self.log_queue.put(("status", f"{state}||{subtitle}"))

    def _poll_events(self) -> None:
        while True:
            try:
                kind, payload = self.log_queue.get_nowait()
            except queue.Empty:
                break

            if kind == "log":
                self.log_box.config(state="normal")
                self.log_box.insert("end", payload + "\n")
                self.log_box.see("end")
                self.log_box.config(state="disabled")
            elif kind == "status":
                state, _, subtitle = payload.partition("||")
                if state == "STREAMING":
                    self.status_badge.config(text="  LIVE  ", bg=EMERALD_DARK, fg="#6ee7b7")
                    self.hero_title.config(text="Wireless Speaker Active", fg="#6ee7b7")
                    self.power_btn.config(text="■  Stop Speaker", bg=ROSE, fg="#fff", activebackground="#fb7185")
                elif state == "CONNECTING":
                    self.status_badge.config(text="  CONNECTING  ", bg="#0c2d42", fg=CYAN)
                    self.hero_title.config(text="Connecting to Phone…", fg=CYAN)
                    self.power_btn.config(text="■  Cancel", bg=AMBER, fg="#1c1202", activebackground="#fbbf24")
                elif state == "ERROR":
                    self.status_badge.config(text="  ERROR  ", bg="#450a18", fg="#fda4af")
                    self.hero_title.config(text="Connection Issue", fg="#fda4af")
                    self.power_btn.config(text="▶  Start Speaker", bg=EMERALD, fg="#031a12", activebackground="#34d399")
                else:
                    self.status_badge.config(text="  IDLE  ", bg=CARD_ALT, fg=TEXT_DIM)
                    self.hero_title.config(text="Ready to Connect", fg=TEXT)
                    self.power_btn.config(text="▶  Start Speaker", bg=EMERALD, fg="#031a12", activebackground="#34d399")
                if subtitle:
                    self.hero_sub.config(text=subtitle)
            elif kind == "scan_result":
                data = json.loads(payload)
                connect_addrs = data.get("connect", [])
                pairing_addrs = data.get("pairing", [])
                devices = data.get("devices", [])

                combo_vals = list(dict.fromkeys(devices + connect_addrs))
                if self.phone_var.get().strip() and self.phone_var.get().strip() not in combo_vals:
                    combo_vals.insert(0, self.phone_var.get().strip())
                self.phone_combo["values"] = combo_vals

                if not self.phone_var.get().strip():
                    if devices:
                        self.phone_var.set(devices[0])
                    elif connect_addrs:
                        self.phone_var.set(connect_addrs[0])

                if pairing_addrs and not self.pair_addr_var.get().strip():
                    self.pair_addr_var.set(pairing_addrs[0])

                parts = []
                if devices:
                    parts.append(f"Connected: {', '.join(devices)}")
                if connect_addrs:
                    parts.append(f"Found on Wi-Fi: {', '.join(connect_addrs)}")
                if pairing_addrs:
                    parts.append(f"Pairing ready: {', '.join(pairing_addrs)}")
                self.discovered_label.config(
                    text="  |  ".join(parts)
                    if parts
                    else "No phone auto-detected yet — enable Wireless Debugging on your phone or enter IP:Port manually.",
                    fg="#6ee7b7" if (devices or connect_addrs) else TEXT_FAINT,
                )
            elif kind == "tools_refreshed":
                self._refresh_tools()

        self.root.after(120, self._poll_events)

    # ---- Tool discovery & winget installer ----

    def _refresh_tools(self) -> None:
        self.adb_bin = find_tool("adb")
        self.scrcpy_bin = find_tool("scrcpy")
        if self.adb_bin and self.scrcpy_bin:
            self.tool_banner.pack_forget()
            self._log(f"Ready — adb: {self.adb_bin}")
            self._log(f"Ready — scrcpy: {self.scrcpy_bin}")
        else:
            missing = []
            if not self.scrcpy_bin:
                missing.append("scrcpy")
            if not self.adb_bin:
                missing.append("adb")
            self.tool_label.config(text=f"Missing required tool(s): {', '.join(missing)}. Click to install automatically.")
            self.tool_banner.pack(fill="x", padx=18, pady=(0, 10), before=self.hero_frame)
            self._log(f"Missing {', '.join(missing)}. Use One-Click Install or run: winget install Genymobile.scrcpy")

    def install_scrcpy(self) -> None:
        if os.name != "nt":
            self.messagebox.showinfo("Windows Only", "One-Click Install uses winget on Windows.")
            return
        self.install_btn.config(state="disabled", text="Installing…")
        self._log("Running: winget install --id Genymobile.scrcpy --accept-source-agreements --accept-package-agreements")

        def worker() -> None:
            try:
                proc = subprocess.Popen(
                    [
                        "winget",
                        "install",
                        "--id",
                        "Genymobile.scrcpy",
                        "-e",
                        "--accept-source-agreements",
                        "--accept-package-agreements",
                    ],
                    stdout=subprocess.PIPE,
                    stderr=subprocess.STDOUT,
                    text=True,
                    creationflags=SUBPROCESS_FLAGS,
                )
                assert proc.stdout is not None
                for line in proc.stdout:
                    line = line.strip()
                    if line:
                        self._log(line)
                rc = proc.wait()
                if rc == 0:
                    self._log("scrcpy + adb installed successfully!")
                else:
                    self._log(f"winget exited with code {rc}.")
            except FileNotFoundError:
                self._log("winget not found. Download scrcpy from https://github.com/Genymobile/scrcpy/releases")
            except Exception as exc:
                self._log(f"Install error: {exc}")
            finally:
                self.root.after(0, lambda: self.install_btn.config(state="normal", text="One-Click Install (winget)"))
                self.log_queue.put(("tools_refreshed", ""))

        threading.Thread(target=worker, daemon=True).start()

    # ---- ADB actions ----

    def _run_cmd(self, cmd: list[str], timeout: float = 12.0) -> tuple[int, str]:
        try:
            proc = subprocess.run(
                cmd,
                capture_output=True,
                text=True,
                timeout=timeout,
                creationflags=SUBPROCESS_FLAGS,
            )
            out = ((proc.stdout or "") + "\n" + (proc.stderr or "")).strip()
            return proc.returncode, out
        except subprocess.TimeoutExpired:
            return 1, "Command timed out"
        except Exception as exc:
            return 1, str(exc)

    def scan_devices(self) -> None:
        if not self.adb_bin:
            return
        self._log("Scanning Wi-Fi for Android phones (adb mdns + devices)…")

        def worker() -> None:
            _rc, mdns_out = self._run_cmd([self.adb_bin, "mdns", "services"], timeout=8.0)
            services = parse_mdns_services(mdns_out)
            _rc2, dev_out = self._run_cmd([self.adb_bin, "devices"], timeout=8.0)
            online = [d["serial"] for d in parse_adb_devices(dev_out) if d["state"] == "device"]
            payload = {
                "connect": [e["addr"] for e in services["connect"]],
                "pairing": [e["addr"] for e in services["pairing"]],
                "devices": online,
            }
            self.log_queue.put(("scan_result", json.dumps(payload)))
            if online:
                self._log(f"Online device(s): {', '.join(online)}")
            if payload["connect"]:
                self._log(f"Discovered Wireless Debugging endpoint(s): {', '.join(payload['connect'])}")
            if payload["pairing"]:
                self._log(f"Discovered Pairing endpoint(s): {', '.join(payload['pairing'])}")
            if not online and not payload["connect"] and not payload["pairing"]:
                self._log("No Android devices discovered yet. Make sure Wireless Debugging is ON.")

        threading.Thread(target=worker, daemon=True).start()

    def pair_phone(self) -> None:
        if not self.adb_bin:
            self.messagebox.showerror("adb Missing", "Install scrcpy + adb first using the button above.")
            return
        addr = self.pair_addr_var.get().strip()
        code = self.pair_code_var.get().strip()
        if not validate_endpoint(addr):
            self.messagebox.showwarning("Invalid Pairing IP:Port", "Enter IP:Port shown on the phone pairing dialog, e.g. 192.168.29.50:37123")
            return
        if not re.fullmatch(r"\d{6}", code):
            self.messagebox.showwarning("Invalid Pairing Code", "Enter the 6-digit pairing code shown on your phone.")
            return

        self._log(f"Pairing with {addr}…")

        def worker() -> None:
            rc, out = self._run_cmd([self.adb_bin, "pair", addr, code], timeout=20.0)
            self._log(out or f"adb pair exited with {rc}")
            if rc == 0 and "successfully paired" in out.lower():
                self._log("Paired! Scanning for connect endpoint…")
                time.sleep(0.5)
                self.root.after(0, self.scan_devices)

        threading.Thread(target=worker, daemon=True).start()

    def connect_phone(self) -> None:
        if not self.adb_bin:
            self.messagebox.showerror("adb Missing", "Install scrcpy + adb first using the button above.")
            return
        addr = self.phone_var.get().strip()
        if not addr:
            self.messagebox.showwarning("No Phone Address", "Enter your phone's Connect IP:Port or click Auto-Detect Phone.")
            return
        self._save_config()
        self._log(f"Connecting ADB to {addr}…")

        def worker() -> None:
            rc, out = self._run_cmd([self.adb_bin, "connect", addr], timeout=12.0)
            self._log(out or f"adb connect exited with {rc}")
            self.root.after(0, self.scan_devices)

        threading.Thread(target=worker, daemon=True).start()

    # ---- Streaming ----

    def toggle_speaker(self) -> None:
        if self.running_stream:
            self.stop_speaker()
        else:
            self.start_speaker()

    def start_speaker(self) -> None:
        if not self.adb_bin or not self.scrcpy_bin:
            self.messagebox.showerror("Tools Missing", "Click 'One-Click Install (winget)' at the top to install scrcpy + adb first.")
            return

        self._save_config()
        target = self.phone_var.get().strip()
        codec = self._selected_codec()
        source = self._selected_source()
        buffer_ms = int(round(self.buffer_var.get() / 10) * 10)
        keep_phone = bool(self.dup_var.get())
        record_on = bool(self.rec_var.get())

        self.running_stream = True
        self.user_stopped = False
        self._set_status("CONNECTING", "Preparing lossless Wi-Fi audio stream…")

        def worker() -> None:
            while self.running_stream and not self.user_stopped:
                serial = target
                # Auto-pick connected device or mDNS discovered phone if blank
                if not serial:
                    _rc, dev_out = self._run_cmd([self.adb_bin, "devices"], timeout=6.0)
                    online = [d["serial"] for d in parse_adb_devices(dev_out) if d["state"] == "device"]
                    if online:
                        serial = online[0]
                    else:
                        _rcm, mdns_out = self._run_cmd([self.adb_bin, "mdns", "services"], timeout=6.0)
                        c_list = parse_mdns_services(mdns_out)["connect"]
                        if c_list:
                            serial = c_list[0]["addr"]

                if not serial:
                    self._log("No phone found. Turn on Wireless Debugging and click Pair Phone first if new.")
                    self._set_status("ERROR", "No phone found — pair or enter Connect IP:Port")
                    self.running_stream = False
                    return

                # Ensure Wi-Fi IP:Port endpoint is connected via adb before starting scrcpy
                if validate_endpoint(serial):
                    self._log(f"Ensuring ADB connection to {serial}…")
                    _rc, out = self._run_cmd([self.adb_bin, "connect", serial], timeout=10.0)
                    if out:
                        self._log(out)
                    if "failed" in out.lower() or "refused" in out.lower():
                        # Try refreshing the phone's Wireless Debugging port via mDNS automatically
                        _rcm, mdns_out = self._run_cmd([self.adb_bin, "mdns", "services"], timeout=6.0)
                        c_list = parse_mdns_services(mdns_out)["connect"]
                        if c_list and c_list[0]["addr"] != serial:
                            new_addr = c_list[0]["addr"]
                            self._log(f"Found updated phone port via mDNS: {new_addr}")
                            target = new_addr
                            self.root.after(0, lambda a=new_addr: self.phone_var.set(a))
                            continue
                        if not self.config.auto_reconnect or self.user_stopped:
                            self._set_status("ERROR", "Could not connect — check phone Wireless Debugging port")
                            self.running_stream = False
                            return
                        self._log("Retrying in 3s…")
                        time.sleep(3.0)
                        continue

                record_path: Optional[Path] = None
                if record_on:
                    RECORDINGS_DIR.mkdir(parents=True, exist_ok=True)
                    stamp = datetime.datetime.now().strftime("%Y%m%d_%H%M%S")
                    record_path = RECORDINGS_DIR / f"airwave_{stamp}{recording_extension(codec)}"
                    self._log(f"Recording lossless audio to: {record_path}")

                cmd = build_scrcpy_command(
                    scrcpy_bin=self.scrcpy_bin,
                    serial=serial,
                    codec=codec,
                    audio_source=source,
                    buffer_ms=buffer_ms,
                    keep_phone_audio=keep_phone,
                    record_path=record_path,
                )
                self.active_serial = serial
                self._log("Starting: " + " ".join(cmd))
                self._set_status("STREAMING", f"Connected to {serial} · playing through laptop speakers")

                try:
                    proc = subprocess.Popen(
                        cmd,
                        stdout=subprocess.PIPE,
                        stderr=subprocess.STDOUT,
                        text=True,
                        creationflags=SUBPROCESS_FLAGS,
                    )
                    self.stream_proc = proc
                    assert proc.stdout is not None
                    for line in proc.stdout:
                        line = line.strip()
                        if line:
                            self._log(line)
                    rc = proc.wait()
                except Exception as exc:
                    self._log(f"scrcpy launch error: {exc}")
                    rc = 1
                finally:
                    self.stream_proc = None

                if self.user_stopped or not self.running_stream:
                    break

                self._log(f"Stream stopped (exit code {rc}).")
                if not self.config.auto_reconnect:
                    self._set_status("ERROR" if rc != 0 else "IDLE", "Stream ended")
                    self.running_stream = False
                    return

                self._set_status("CONNECTING", "Connection dropped — reconnecting in 3s…")
                for _ in range(30):
                    if self.user_stopped or not self.running_stream:
                        break
                    time.sleep(0.1)

            self.running_stream = False
            self._set_status("IDLE", "Speaker stopped — click Start Speaker to resume")

        threading.Thread(target=worker, daemon=True).start()

    def stop_speaker(self) -> None:
        self.user_stopped = True
        self.running_stream = False
        proc = self.stream_proc
        if proc is not None and proc.poll() is None:
            self._log("Stopping wireless speaker stream…")
            try:
                proc.terminate()
            except Exception:
                pass
            threading.Thread(target=self._force_kill_later, args=(proc,), daemon=True).start()
        self._set_status("IDLE", "Speaker stopped")

    def _force_kill_later(self, proc: subprocess.Popen) -> None:
        try:
            proc.wait(timeout=2.0)
        except Exception:
            try:
                proc.kill()
            except Exception:
                pass

    def _on_close(self) -> None:
        self.stop_speaker()
        self._save_config()
        self.root.destroy()


def main() -> None:
    import tkinter as tk

    root = tk.Tk()
    LosslessSpeakerGUI(root)
    root.mainloop()


if __name__ == "__main__":
    main()
