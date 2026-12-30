from __future__ import annotations

import asyncio
import json
import ssl
import struct
from collections.abc import Mapping
from typing import Any

from .channels import (
    FATAL_CLOSE_REASONS,
    ChannelEvent,
    ChannelSocketOptions,
    PresenceMember,
    compute_backoff,
    encode_channel_frame,
    resolve_auth_header,
    socket_url,
    validate_channel_name,
    ws_decode_close,
    ws_encode_frame,
    ws_handshake_request,
    ws_verify_handshake,
)
from .errors import TerraScaleError
from .transport import AsyncTransport


class _AsyncWsConn:
    def __init__(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        self._reader = reader
        self._writer = writer
        self._write_lock = asyncio.Lock()
        self._closed = False

    @classmethod
    async def connect(cls, url: str, auth_header: str | None, extra_headers: Mapping[str, str], timeout: float = 15.0) -> _AsyncWsConn:
        raw_req, expected, host, port, use_tls = ws_handshake_request(url, auth_header, extra_headers)
        ssl_ctx = ssl.create_default_context() if use_tls else None
        reader, writer = await asyncio.wait_for(
            asyncio.open_connection(host, port, ssl=ssl_ctx, server_hostname=host if use_tls else None),
            timeout=timeout,
        )
        writer.write(raw_req)
        await writer.drain()
        head = await asyncio.wait_for(reader.readuntil(b"\r\n\r\n"), timeout=timeout)
        ws_verify_handshake(head[:-4], expected)
        return cls(reader, writer)

    async def send_text(self, payload: bytes) -> None:
        frame = ws_encode_frame(0x1, payload)
        async with self._write_lock:
            if not self._closed:
                self._writer.write(frame)
                await self._writer.drain()

    async def send_pong(self, payload: bytes) -> None:
        frame = ws_encode_frame(0xA, payload[:125])
        async with self._write_lock:
            if not self._closed:
                try:
                    self._writer.write(frame)
                    await self._writer.drain()
                except OSError:
                    pass

    async def recv_frame(self) -> tuple[str, Any]:
        frag_buf = bytearray()
        in_frag = False
        while True:
            hdr = await self._reader.readexactly(2)
            fin = (hdr[0] & 0x80) != 0
            opcode = hdr[0] & 0x0F
            masked = (hdr[1] & 0x80) != 0
            length = hdr[1] & 0x7F
            if length == 126:
                length = struct.unpack("!H", await self._reader.readexactly(2))[0]
            elif length == 127:
                length = struct.unpack("!Q", await self._reader.readexactly(8))[0]
            mask = await self._reader.readexactly(4) if masked else b""
            payload = await self._reader.readexactly(length) if length > 0 else b""
            if masked:
                payload = bytes(b ^ mask[i & 3] for i, b in enumerate(payload))
            if opcode == 0x8:
                return "close", ws_decode_close(payload)
            if opcode == 0x9:
                await self.send_pong(payload)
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

    async def close(self, code: int = 1000, reason: str = "") -> None:
        async with self._write_lock:
            if self._closed:
                return
            self._closed = True
            try:
                body = struct.pack("!H", code) + reason.encode("utf-8")[:123]
                self._writer.write(ws_encode_frame(0x8, body))
                await self._writer.drain()
            except OSError:
                pass
            try:
                self._writer.close()
                await self._writer.wait_closed()
            except OSError:
                pass


class AsyncChannel:
    def __init__(self, sock: AsyncChannelSocket, name: str, bufsize: int) -> None:
        self._socket = sock
        self.name = name
        self._events: asyncio.Queue[ChannelEvent | None] = asyncio.Queue(maxsize=max(1, bufsize))
        self._joined = asyncio.Event()
        self._join_error: TerraScaleError | None = None
        self._members: list[PresenceMember] = []
        self._tracked: Any = None
        self._has_tracked = False
        self._left = False

    def presence(self) -> list[PresenceMember]:
        return list(self._members)

    async def broadcast(self, event: str, data: Any = None) -> None:
        if not event:
            raise TerraScaleError("invalid", "invalid_event", "Channel event name must not be empty.")
        await self._socket._send({"op": "broadcast", "channel": self.name, "event": event, "data": data})

    async def track(self, data: Any = None) -> None:
        self._tracked = data
        self._has_tracked = True
        await self._socket._send({"op": "track", "channel": self.name, "data": data})

    async def untrack(self) -> None:
        self._has_tracked = False
        self._tracked = None
        await self._socket._send({"op": "untrack", "channel": self.name})

    async def recv(self) -> ChannelEvent | None:
        return await self._events.get()

    async def leave(self) -> None:
        if self._left:
            return
        self._left = True
        await self._socket._leave(self.name)
        self._close_queue()

    def _push(self, event: ChannelEvent) -> None:
        if self._events.full():
            try:
                self._events.get_nowait()
            except asyncio.QueueEmpty:
                pass
        try:
            self._events.put_nowait(event)
        except asyncio.QueueFull:
            pass

    def _close_queue(self) -> None:
        try:
            self._events.put_nowait(None)
        except asyncio.QueueFull:
            pass


class AsyncChannelSocket:
    def __init__(self, transport: AsyncTransport, path: str, options: ChannelSocketOptions | None = None) -> None:
        self._transport = transport
        self._path = path
        self._options = options or ChannelSocketOptions()
        self._channels: dict[str, AsyncChannel] = {}
        self._conn: _AsyncWsConn | None = None
        self._closed = False
        self._status = "connecting"
        self._error: TerraScaleError | None = None
        self._fatal_reason: str | None = None
        self._retry_after_ms: int | None = None
        self._stop_event = asyncio.Event()
        self._task: asyncio.Task[None] | None = None

    @classmethod
    async def connect(cls, transport: AsyncTransport, path: str, options: ChannelSocketOptions | None = None) -> AsyncChannelSocket:
        self = cls(transport, path, options)
        self._conn = await self._dial()
        self._status = "open"
        self._task = asyncio.create_task(self._run())
        return self

    @property
    def status(self) -> str:
        return self._status

    @property
    def error(self) -> TerraScaleError | None:
        return self._error

    async def _dial(self) -> _AsyncWsConn:
        url = socket_url(self._transport.state.root, self._path)
        auth = resolve_auth_header(self._transport.state)
        return await _AsyncWsConn.connect(url, auth, self._options.extra_headers)

    async def _send(self, frame: Mapping[str, Any]) -> None:
        payload = encode_channel_frame(frame)
        if self._closed:
            raise self._error or TerraScaleError("aborted", "socket_closed", "The channel socket is closed.")
        conn = self._conn
        if conn is None:
            raise TerraScaleError("network", "socket_closed", "The channel socket is reconnecting.")
        await conn.send_text(payload)

    async def join(self, name: str) -> AsyncChannel:
        validate_channel_name(name)
        if self._closed:
            raise self._error or TerraScaleError("aborted", "socket_closed", "The channel socket is closed.")
        ch = AsyncChannel(self, name, self._options.buffer)
        self._channels[name] = ch
        await self._send({"op": "subscribe", "channel": name})
        try:
            await asyncio.wait_for(ch._joined.wait(), timeout=self._options.join_timeout)
        except asyncio.TimeoutError as exc:
            await self._leave(name)
            raise TerraScaleError("timeout", "timeout", f"Timed out subscribing to channel '{name}'.") from exc
        if ch._join_error is not None:
            await self._leave(name)
            raise ch._join_error
        return ch

    async def _leave(self, name: str) -> None:
        removed = self._channels.pop(name, None)
        conn = self._conn if not self._closed else None
        if removed is not None and conn is not None:
            try:
                await conn.send_text(encode_channel_frame({"op": "unsubscribe", "channel": name}))
            except OSError:
                pass

    async def close(self) -> None:
        if self._closed:
            return
        self._closed = True
        self._status = "closed"
        self._stop_event.set()
        conn = self._conn
        self._conn = None
        if conn is not None:
            await conn.close(1000, "closed")
        if self._task is not None:
            self._task.cancel()
            try:
                await self._task
            except (asyncio.CancelledError, OSError):
                pass
        for ch in list(self._channels.values()):
            ch._join_error = ch._join_error or TerraScaleError("aborted", "socket_closed", "The channel socket is closed.")
            ch._joined.set()
            ch._close_queue()
        self._channels.clear()

    async def _fail(self, error: TerraScaleError) -> None:
        self._closed = True
        self._status = "closed"
        self._error = error
        self._stop_event.set()
        conn = self._conn
        self._conn = None
        if conn is not None:
            await conn.close()
        for ch in list(self._channels.values()):
            ch._join_error = error
            ch._joined.set()
            ch._push(ChannelEvent(op="error", channel=ch.name, code=error.code, message=error.message))
            ch._close_queue()
        self._channels.clear()

    async def _run(self) -> None:
        attempt = 0
        while not self._stop_event.is_set():
            conn = self._conn
            if conn is not None:
                reason = await self._read_loop(conn)
                if self._stop_event.is_set():
                    return
                fatal = self._fatal_reason or (reason if reason in FATAL_CLOSE_REASONS else None)
                if fatal is not None:
                    await self._fail(TerraScaleError("http", fatal, f"The connection was closed: {fatal}."))
                    return
            if not self._options.reconnect:
                await self._fail(TerraScaleError("network", "socket_closed", "The channel socket closed."))
                return
            if self._options.max_reconnect_attempts is not None and attempt >= self._options.max_reconnect_attempts:
                await self._fail(TerraScaleError("network", "socket_closed", "Channel reconnect limit reached."))
                return
            self._status = "reconnecting"
            retry_ms = self._retry_after_ms
            self._retry_after_ms = None
            delay = compute_backoff(attempt, self._options.min_reconnect_delay, self._options.max_reconnect_delay, retry_ms)
            attempt += 1
            await asyncio.sleep(delay)
            if self._stop_event.is_set():
                return
            try:
                new_conn = await self._dial()
            except TerraScaleError as err:
                if err.status in (401, 403):
                    await self._fail(err)
                    return
                continue
            except (OSError, asyncio.TimeoutError):
                continue
            if self._closed:
                await new_conn.close()
                return
            self._conn = new_conn
            self._status = "open"
            attempt = 0
            for ch in list(self._channels.values()):
                try:
                    await new_conn.send_text(encode_channel_frame({"op": "subscribe", "channel": ch.name}))
                    if ch._has_tracked:
                        await new_conn.send_text(encode_channel_frame({"op": "track", "channel": ch.name, "data": ch._tracked}))
                except OSError:
                    break

    async def _read_loop(self, conn: _AsyncWsConn) -> str:
        try:
            while not self._stop_event.is_set():
                kind, data = await conn.recv_frame()
                if kind == "close":
                    _code, reason = data
                    return reason
                if kind == "text":
                    self._handle_text(data)
        except (asyncio.IncompleteReadError, EOFError, OSError):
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
