from __future__ import annotations

import base64
import hashlib
import json
import os
import queue
import random
import re
import socket
import ssl
import struct
import threading
import time
from collections.abc import Mapping
from dataclasses import dataclass, field
from typing import Any
from urllib.parse import urlparse

from .errors import TerraScaleError
from .transport import SyncTransport, TransportState

MAX_CHANNEL_FRAME_BYTES = 64 * 1024
DEFAULT_CHANNEL_PING_INTERVAL = 25.0
DEFAULT_CHANNEL_BUFFER = 256
MAX_RECONNECT_DELAY = 30.0
_CHANNEL_NAME_RE = re.compile(r"^[A-Za-z0-9_:-]{1,96}$")
_WS_GUID = b"258EAFA5-E914-47DA-95CA-C5AB0DC85B11"

FATAL_CLOSE_REASONS: frozenset[str] = frozenset(
    {
        "api_key_revoked",
        "session_revoked",
        "unauthorized",
        "forbidden",
        "insufficient_scope",
        "insufficient_role",
        "project_deleted",
        "database_deleted",
        "quota_exceeded",
    }
)


@dataclass(frozen=True, slots=True)
class PresenceMember:
    id: str
    data: Any = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> PresenceMember:
        return cls(id=str(raw.get("id", "")), data=raw.get("data"))


@dataclass(frozen=True, slots=True)
class ChannelEvent:
    op: str
    channel: str
    event: str | None = None
    data: Any = None
    code: str | None = None
    message: str | None = None
    retry_after_ms: int | None = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> ChannelEvent:
        raw_retry = raw.get("retryAfterMs")
        retry_ms = int(raw_retry) if isinstance(raw_retry, (int, float)) and raw_retry > 0 else None
        return cls(
            op=str(raw.get("op", "")),
            channel=str(raw.get("channel", "")),
            event=str(raw["event"]) if raw.get("event") is not None else None,
            data=raw.get("data"),
            code=str(raw["code"]) if raw.get("code") is not None else None,
            message=str(raw["message"]) if raw.get("message") is not None else None,
            retry_after_ms=retry_ms,
        )

    def presence(self) -> list[PresenceMember]:
        if not isinstance(self.data, list):
            return []
        return [PresenceMember.from_dict(item) for item in self.data if isinstance(item, Mapping)]

    def error(self) -> TerraScaleError | None:
        if self.op != "error":
            return None
        code = self.code or "internal_error"
        msg = self.message or "Channel request failed."
        return TerraScaleError("http", code, msg)


@dataclass(frozen=True, slots=True)
class ChannelSocketOptions:
    reconnect: bool = True
    min_reconnect_delay: float = 0.5
    max_reconnect_delay: float = MAX_RECONNECT_DELAY
    max_reconnect_attempts: int | None = None
    ping_interval: float = DEFAULT_CHANNEL_PING_INTERVAL
    buffer: int = DEFAULT_CHANNEL_BUFFER
    join_timeout: float = 30.0
    extra_headers: Mapping[str, str] = field(default_factory=dict)


def validate_channel_name(name: str) -> None:
    if not _CHANNEL_NAME_RE.match(name):
        raise TerraScaleError("invalid", "invalid_channel", "Channel name must match ^[A-Za-z0-9_:-]{1,96}$.")


def encode_channel_frame(frame: Mapping[str, Any]) -> bytes:
    raw = json.dumps(frame, separators=(",", ":")).encode("utf-8")
    if len(raw) > MAX_CHANNEL_FRAME_BYTES:
        raise TerraScaleError("invalid", "frame_too_large", "Channel frames are limited to 64 KiB.")
    return raw


def socket_url(base_url: str, path: str) -> str:
    parsed = urlparse(base_url.rstrip("/"))
    scheme = "wss" if parsed.scheme == "https" else "ws"
    return f"{scheme}://{parsed.netloc}{path}"


def ws_handshake_request(url: str, auth_header: str | None, extra_headers: Mapping[str, str] | None = None) -> tuple[bytes, str, str, int, bool]:
    parsed = urlparse(url)
    use_tls = parsed.scheme == "wss"
    host = parsed.hostname or "127.0.0.1"
    port = parsed.port or (443 if use_tls else 80)
    target = parsed.path or "/"
    if parsed.query:
        target = f"{target}?{parsed.query}"
    host_header = f"{host}:{port}" if parsed.port else host
    key = base64.b64encode(os.urandom(16)).decode("ascii")
    expected_accept = base64.b64encode(hashlib.sha1(key.encode("ascii") + _WS_GUID).digest()).decode("ascii")
    lines = [
        f"GET {target} HTTP/1.1",
        f"Host: {host_header}",
        "Connection: Upgrade",
        "Upgrade: websocket",
        "Sec-WebSocket-Version: 13",
        f"Sec-WebSocket-Key: {key}",
    ]
    if auth_header:
        lines.append(f"Authorization: {auth_header}")
    if extra_headers:
        for name, val in extra_headers.items():
            if name.lower() != "authorization":
                lines.append(f"{name}: {val}")
    lines.append("")
    lines.append("")
    return "\r\n".join(lines).encode("ascii"), expected_accept, host, port, use_tls


def ws_verify_handshake(head: bytes, expected_accept: str) -> None:
    text = head.decode("latin-1")
    lines = text.split("\r\n")
    status_line = lines[0] if lines else ""
    parts = status_line.split(" ", 2)
    status = int(parts[1]) if len(parts) >= 2 and parts[1].isdigit() else 0
    if status != 101:
        raise TerraScaleError("http", "websocket_upgrade_failed", f"WebSocket upgrade failed with HTTP {status}.", status=status or None)
    accept = ""
    for line in lines[1:]:
        if ":" in line:
            k, v = line.split(":", 1)
            if k.strip().lower() == "sec-websocket-accept":
                accept = v.strip()
                break
    if accept != expected_accept:
        raise TerraScaleError("network", "protocol_error", "WebSocket server returned an invalid Sec-WebSocket-Accept header.")


def ws_encode_frame(opcode: int, payload: bytes) -> bytes:
    length = len(payload)
    mask = os.urandom(4)
    if length <= 125:
        header = struct.pack("!BB", 0x80 | opcode, 0x80 | length)
    elif length <= 65535:
        header = struct.pack("!BBH", 0x80 | opcode, 0x80 | 126, length)
    else:
        header = struct.pack("!BBQ", 0x80 | opcode, 0x80 | 127, length)
    masked = bytes(b ^ mask[i & 3] for i, b in enumerate(payload))
    return header + mask + masked


def ws_decode_close(payload: bytes) -> tuple[int, str]:
    if len(payload) < 2:
        return 1005, ""
    code = struct.unpack("!H", payload[:2])[0]
    reason = payload[2:].decode("utf-8", errors="replace") if len(payload) > 2 else ""
    return code, reason


def compute_backoff(attempt: int, min_delay: float, max_delay: float, retry_after_ms: int | None) -> float:
    if retry_after_ms is not None and retry_after_ms > 0:
        return min(retry_after_ms / 1000.0, 60.0)
    cap = min(max_delay, min_delay * (2 ** min(attempt, 10)))
    return random.uniform(cap * 0.25, cap)


def resolve_auth_header(state: TransportState) -> str | None:
    return state._bearer_header()


class _SyncWsConn:
    def __init__(self, url: str, auth_header: str | None, extra_headers: Mapping[str, str], timeout: float = 15.0) -> None:
        raw_req, expected, host, port, use_tls = ws_handshake_request(url, auth_header, extra_headers)
        sock = socket.create_connection((host, port), timeout=timeout)
        sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        if use_tls:
            ctx = ssl.create_default_context()
            sock = ctx.wrap_socket(sock, server_hostname=host)
        sock.settimeout(None)
        self._sock = sock
        self._write_lock = threading.Lock()
        self._buf = bytearray()
        self._closed = False
        sock.sendall(raw_req)
        while True:
            idx = self._buf.find(b"\r\n\r\n")
            if idx >= 0:
                head = bytes(self._buf[:idx])
                del self._buf[: idx + 4]
                break
            chunk = sock.recv(4096)
            if not chunk:
                sock.close()
                raise TerraScaleError("network", "socket_closed", "Connection closed during WebSocket handshake.")
            self._buf.extend(chunk)
            if len(self._buf) > 32768:
                sock.close()
                raise TerraScaleError("network", "protocol_error", "WebSocket handshake response too large.")
        ws_verify_handshake(head, expected)

    def _read_exact(self, n: int) -> bytes:
        while len(self._buf) < n:
            chunk = self._sock.recv(max(4096, n - len(self._buf)))
            if not chunk:
                raise EOFError("socket closed")
            self._buf.extend(chunk)
        out = bytes(self._buf[:n])
        del self._buf[:n]
        return out

    def send_text(self, payload: bytes) -> None:
        frame = ws_encode_frame(0x1, payload)
        with self._write_lock:
            if not self._closed:
                self._sock.sendall(frame)

    def send_pong(self, payload: bytes) -> None:
        frame = ws_encode_frame(0xA, payload[:125])
        with self._write_lock:
            if not self._closed:
                try:
                    self._sock.sendall(frame)
                except OSError:
                    pass

    def send_ping(self) -> None:
        frame = ws_encode_frame(0x9, b"")
        with self._write_lock:
            if not self._closed:
                try:
                    self._sock.sendall(frame)
                except OSError:
                    pass

    def recv_frame(self) -> tuple[str, Any]:
        frag_buf = bytearray()
        in_frag = False
        while True:
            hdr = self._read_exact(2)
            fin = (hdr[0] & 0x80) != 0
            opcode = hdr[0] & 0x0F
            masked = (hdr[1] & 0x80) != 0
            length = hdr[1] & 0x7F
            if length == 126:
                length = struct.unpack("!H", self._read_exact(2))[0]
            elif length == 127:
                length = struct.unpack("!Q", self._read_exact(8))[0]
            mask = self._read_exact(4) if masked else b""
            payload = self._read_exact(length) if length > 0 else b""
            if masked:
                payload = bytes(b ^ mask[i & 3] for i, b in enumerate(payload))
            if opcode == 0x8:
                return "close", ws_decode_close(payload)
            if opcode == 0x9:
                self.send_pong(payload)
                continue
            if opcode == 0xA:
                continue
            if opcode == 0x1:
                if fin:
                    return "text", payload.decode("utf-8", errors="replace")
                frag_buf = bytearray(payload)
                in_frag = True
            elif opcode == 0x0 and in_frag:
                frag_buf.extend(payload)
                if fin:
                    in_frag = False
                    return "text", frag_buf.decode("utf-8", errors="replace")

    def close(self, code: int = 1000, reason: str = "") -> None:
        with self._write_lock:
            if self._closed:
                return
            self._closed = True
            try:
                body = struct.pack("!H", code) + reason.encode("utf-8")[:123]
                self._sock.sendall(ws_encode_frame(0x8, body))
            except OSError:
                pass
            try:
                self._sock.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            try:
                self._sock.close()
            except OSError:
                pass


class Channel:
    def __init__(self, sock: ChannelSocket, name: str, bufsize: int) -> None:
        self._socket = sock
        self.name = name
        self._events: queue.Queue[ChannelEvent | None] = queue.Queue(maxsize=max(1, bufsize))
        self._joined = threading.Event()
        self._join_error: TerraScaleError | None = None
        self._members: list[PresenceMember] = []
        self._tracked: Any = None
        self._has_tracked = False
        self._left = False

    def presence(self) -> list[PresenceMember]:
        return list(self._members)

    def broadcast(self, event: str, data: Any = None) -> None:
        if not event:
            raise TerraScaleError("invalid", "invalid_event", "Channel event name must not be empty.")
        self._socket._send({"op": "broadcast", "channel": self.name, "event": event, "data": data})

    def track(self, data: Any = None) -> None:
        self._tracked = data
        self._has_tracked = True
        self._socket._send({"op": "track", "channel": self.name, "data": data})

    def untrack(self) -> None:
        self._has_tracked = False
        self._tracked = None
        self._socket._send({"op": "untrack", "channel": self.name})

    def recv(self, timeout: float | None = None) -> ChannelEvent | None:
        try:
            return self._events.get(timeout=timeout)
        except queue.Empty:
            return None

    def leave(self) -> None:
        if self._left:
            return
        self._left = True
        self._socket._leave(self.name)
        self._close_queue()

    def _push(self, event: ChannelEvent) -> None:
        if self._events.full():
            try:
                self._events.get_nowait()
            except queue.Empty:
                pass
        try:
            self._events.put_nowait(event)
        except queue.Full:
            pass

    def _close_queue(self) -> None:
        try:
            self._events.put_nowait(None)
        except queue.Full:
            pass


class ChannelSocket:
    def __init__(self, transport: SyncTransport, path: str, options: ChannelSocketOptions | None = None) -> None:
        self._transport = transport
        self._path = path
        self._options = options or ChannelSocketOptions()
        self._lock = threading.Lock()
        self._channels: dict[str, Channel] = {}
        self._conn: _SyncWsConn | None = None
        self._closed = False
        self._status = "connecting"
        self._error: TerraScaleError | None = None
        self._fatal_reason: str | None = None
        self._retry_after_ms: int | None = None
        self._stop_event = threading.Event()
        self._conn = self._dial()
        self._status = "open"
        self._reader = threading.Thread(target=self._run, daemon=True)
        self._reader.start()

    @property
    def status(self) -> str:
        return self._status

    @property
    def error(self) -> TerraScaleError | None:
        return self._error

    def _dial(self) -> _SyncWsConn:
        url = socket_url(self._transport.state.root, self._path)
        auth = resolve_auth_header(self._transport.state)
        return _SyncWsConn(url, auth, self._options.extra_headers)

    def _send(self, frame: Mapping[str, Any]) -> None:
        payload = encode_channel_frame(frame)
        with self._lock:
            if self._closed:
                raise self._error or TerraScaleError("aborted", "socket_closed", "The channel socket is closed.")
            conn = self._conn
        if conn is None:
            raise TerraScaleError("network", "socket_closed", "The channel socket is reconnecting.")
        conn.send_text(payload)

    def join(self, name: str) -> Channel:
        validate_channel_name(name)
        ch = Channel(self, name, self._options.buffer)
        with self._lock:
            if self._closed:
                raise self._error or TerraScaleError("aborted", "socket_closed", "The channel socket is closed.")
            self._channels[name] = ch
        self._send({"op": "subscribe", "channel": name})
        if not ch._joined.wait(timeout=self._options.join_timeout):
            self._leave(name)
            raise TerraScaleError("timeout", "timeout", f"Timed out subscribing to channel '{name}'.")
        if ch._join_error is not None:
            self._leave(name)
            raise ch._join_error
        return ch

    def _leave(self, name: str) -> None:
        with self._lock:
            removed = self._channels.pop(name, None)
            conn = self._conn if not self._closed else None
        if removed is not None and conn is not None:
            try:
                conn.send_text(encode_channel_frame({"op": "unsubscribe", "channel": name}))
            except OSError:
                pass

    def close(self) -> None:
        with self._lock:
            if self._closed:
                return
            self._closed = True
            self._status = "closed"
            conn = self._conn
            self._conn = None
            channels = list(self._channels.values())
            self._channels.clear()
        self._stop_event.set()
        if conn is not None:
            conn.close(1000, "closed")
        for ch in channels:
            ch._join_error = ch._join_error or TerraScaleError("aborted", "socket_closed", "The channel socket is closed.")
            ch._joined.set()
            ch._close_queue()

    def _fail(self, error: TerraScaleError) -> None:
        with self._lock:
            self._closed = True
            self._status = "closed"
            self._error = error
            conn = self._conn
            self._conn = None
            channels = list(self._channels.values())
            self._channels.clear()
        self._stop_event.set()
        if conn is not None:
            conn.close()
        for ch in channels:
            ch._join_error = error
            ch._joined.set()
            ch._push(ChannelEvent(op="error", channel=ch.name, code=error.code, message=error.message))
            ch._close_queue()

    def _run(self) -> None:
        attempt = 0
        while not self._stop_event.is_set():
            with self._lock:
                conn = self._conn
            if conn is not None:
                close_reason = self._read_loop(conn)
                if self._stop_event.is_set():
                    return
                fatal = self._fatal_reason or (close_reason if close_reason in FATAL_CLOSE_REASONS else None)
                if fatal is not None:
                    self._fail(TerraScaleError("http", fatal, f"The connection was closed: {fatal}."))
                    return
            if not self._options.reconnect:
                self._fail(TerraScaleError("network", "socket_closed", "The channel socket closed."))
                return
            if self._options.max_reconnect_attempts is not None and attempt >= self._options.max_reconnect_attempts:
                self._fail(TerraScaleError("network", "socket_closed", "Channel reconnect limit reached."))
                return
            self._status = "reconnecting"
            retry_ms = self._retry_after_ms
            self._retry_after_ms = None
            delay = compute_backoff(attempt, self._options.min_reconnect_delay, self._options.max_reconnect_delay, retry_ms)
            attempt += 1
            if self._stop_event.wait(delay):
                return
            try:
                new_conn = self._dial()
            except TerraScaleError as err:
                if err.status in (401, 403):
                    self._fail(err)
                    return
                continue
            except OSError:
                continue
            with self._lock:
                if self._closed:
                    new_conn.close()
                    return
                self._conn = new_conn
                self._status = "open"
                channels = list(self._channels.values())
            attempt = 0
            for ch in channels:
                try:
                    new_conn.send_text(encode_channel_frame({"op": "subscribe", "channel": ch.name}))
                    if ch._has_tracked:
                        new_conn.send_text(encode_channel_frame({"op": "track", "channel": ch.name, "data": ch._tracked}))
                except OSError:
                    break

    def _read_loop(self, conn: _SyncWsConn) -> str:
        try:
            while not self._stop_event.is_set():
                kind, data = conn.recv_frame()
                if kind == "close":
                    _code, reason = data
                    return reason
                if kind == "text":
                    self._handle_text(data)
        except (EOFError, OSError):
            return ""
        return ""

    def _handle_text(self, text: str) -> None:
        try:
            raw = json.loads(text)
        except ValueError:
            return
        if not isinstance(raw, Mapping):
            return
        event = ChannelEvent.from_dict(raw)
        if event.retry_after_ms is not None:
            self._retry_after_ms = event.retry_after_ms
        if event.op == "error" and not event.channel and event.code in FATAL_CLOSE_REASONS:
            self._fatal_reason = event.code
        with self._lock:
            ch = self._channels.get(event.channel)
        if ch is None:
            return
        if event.op == "subscribed":
            ch._joined.set()
        elif event.op == "presence":
            ch._members = event.presence()
        elif event.op == "error" and not ch._joined.is_set():
            ch._join_error = event.error()
            ch._joined.set()
        ch._push(event)
