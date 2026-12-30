from __future__ import annotations

import asyncio
import select
import socket
import ssl
import threading
import time
import zlib
from collections.abc import Sequence
from typing import Any
from urllib.request import getproxies, proxy_bypass

import httpx

MAX_CONNECTIONS = 256
MAX_IDLE = 128
IDLE_SECONDS = 5.0
_MAX_HEAD_BYTES = 256 * 1024
_READ_BYTES = 256 * 1024


class ResponseReader:
    __slots__ = ("_buffer", "_status", "_headers", "_mode", "_left", "_body", "_no_body", "started", "done", "keep_alive")

    def __init__(self, method: str) -> None:
        self._buffer = bytearray()
        self._status = 0
        self._headers: list[tuple[str, str]] = []
        self._mode = "head"
        self._left = 0
        self._body = bytearray()
        self._no_body = method == "HEAD"
        self.started = False
        self.done = False
        self.keep_alive = True

    def feed(self, data: bytes) -> None:
        self.started = True
        if self._mode == "length" and not self._buffer:
            self._body += data
            self._left -= len(data)
        else:
            self._buffer += data
        while self._step():
            pass

    def end(self) -> bool:
        if self._mode == "close":
            self._finish()
        return self.done

    def _finish(self) -> None:
        self.done = True
        if self._buffer:
            self.keep_alive = False

    def _step(self) -> bool:
        if self.done:
            return False
        if self._mode == "head":
            return self._read_head()
        if self._mode == "length":
            if self._buffer:
                taken = self._buffer[: self._left]
                del self._buffer[: len(taken)]
                self._body += taken
                self._left -= len(taken)
            if self._left < 0:
                raise httpx.RemoteProtocolError("The response is longer than its Content-Length.")
            if self._left == 0:
                self._finish()
            return False
        if self._mode == "close":
            self._body += self._buffer
            self._buffer.clear()
            return False
        return self._read_chunk()

    def _read_head(self) -> bool:
        end = self._buffer.find(b"\r\n\r\n")
        if end < 0:
            if len(self._buffer) > _MAX_HEAD_BYTES:
                raise httpx.RemoteProtocolError("The response headers are too long.")
            return False
        lines = self._buffer[:end].decode("latin-1").split("\r\n")
        del self._buffer[: end + 4]
        version, _, rest = lines[0].partition(" ")
        code = rest[:3]
        if not version.startswith("HTTP/1.") or not code.isdigit():
            raise httpx.RemoteProtocolError("The server did not answer with HTTP/1.1.")
        headers = []
        length: int | None = None
        chunked = False
        self.keep_alive = version != "HTTP/1.0"
        for line in lines[1:]:
            name, colon, value = line.partition(":")
            if not colon or name != name.strip():
                raise httpx.RemoteProtocolError("The response has an invalid header.")
            name = name.lower()
            value = value.strip()
            headers.append((name, value))
            if name == "content-length":
                if not value.isdigit() or (length is not None and length != int(value)):
                    raise httpx.RemoteProtocolError("The response has an invalid Content-Length.")
                length = int(value)
            elif name == "transfer-encoding":
                chunked = value.lower() == "chunked"
                if not chunked:
                    raise httpx.RemoteProtocolError("The response has an unknown Transfer-Encoding.")
            elif name == "connection" and "close" in value.lower():
                self.keep_alive = False
        status = int(code)
        if 100 <= status < 200:
            return True
        self._status = status
        self._headers = headers
        if self._no_body or status in (204, 304) or (length == 0 and not chunked):
            self._finish()
        elif chunked:
            self._mode = "chunk"
        elif length is not None:
            self._mode = "length"
            self._left = length
        else:
            self._mode = "close"
            self.keep_alive = False
        return True

    def _read_chunk(self) -> bool:
        end = self._buffer.find(b"\r\n")
        if end < 0:
            return False
        if self._mode == "trailers":
            del self._buffer[: end + 2]
            if end == 0:
                self._finish()
            return True
        try:
            size = int(bytes(self._buffer[:end]).split(b";", 1)[0], 16)
        except ValueError:
            raise httpx.RemoteProtocolError("The response has an invalid chunk.") from None
        if size == 0:
            del self._buffer[: end + 2]
            self._mode = "trailers"
            return True
        if len(self._buffer) < end + size + 4:
            return False
        self._body += self._buffer[end + 2 : end + 2 + size]
        del self._buffer[: end + size + 4]
        return True

    def response(self) -> httpx.Response:
        body = bytes(self._body)
        headers = self._headers
        encoding = next((value.lower() for name, value in headers if name == "content-encoding"), "")
        if encoding in ("gzip", "deflate"):
            try:
                body = zlib.decompress(body, 47 if encoding == "gzip" or body[:1] == b"\x78" else -15)
            except zlib.error as exc:
                raise httpx.DecodingError(str(exc)) from exc
            headers = [pair for pair in headers if pair[0] not in ("content-encoding", "content-length")]
        return httpx.Response(self._status, headers=headers, content=body)


class Origin:
    __slots__ = ("host", "port", "tls")

    def __init__(self, url: httpx.URL) -> None:
        secure = url.scheme == "https"
        self.host = url.host
        self.port = url.port or (443 if secure else 80)
        self.tls = httpx.create_ssl_context() if secure else None
        if self.tls is not None:
            self.tls.set_alpn_protocols(["http/1.1"])


def encode_request(method: str, target: bytes, headers: Sequence[tuple[str, str]], body: bytes | None) -> bytes:
    head = "".join([f"{name}: {value}\r\n" for name, value in headers])
    if head.count("\n") != len(headers) or head.count("\r") != len(headers):
        raise httpx.LocalProtocolError("A request header has an invalid value.")
    return b"%s %s HTTP/1.1\r\n%s\r\n%s" % (method.encode("ascii"), target, head.encode("latin-1"), body or b"")


class _Connection(asyncio.Protocol):
    def __init__(self) -> None:
        self.transport: asyncio.Transport | None = None
        self.idle_since = 0.0
        self.closed = False
        self._reader: ResponseReader | None = None
        self._answer: asyncio.Future[httpx.Response] | None = None
        self._last_read = 0.0

    def connection_made(self, transport: asyncio.BaseTransport) -> None:
        self.transport = transport  # type: ignore[assignment]

    def data_received(self, data: bytes) -> None:
        reader, answer = self._reader, self._answer
        if reader is None or answer is None or answer.done():
            self.abort()
            return
        self._last_read = time.monotonic()
        try:
            reader.feed(data)
            if reader.done:
                answer.set_result(reader.response())
        except Exception as exc:
            self.abort()
            if not answer.done():
                answer.set_exception(exc)

    def connection_lost(self, exc: Exception | None) -> None:
        self.closed = True
        reader, answer = self._reader, self._answer
        if reader is None or answer is None or answer.done():
            return
        try:
            if exc is None and reader.end():
                answer.set_result(reader.response())
                return
        except Exception as failure:
            answer.set_exception(failure)
            return
        message = "The server closed the connection before it answered." if exc is None else str(exc)
        answer.set_exception(httpx.RemoteProtocolError(message) if exc is None else httpx.ReadError(message))

    def abort(self) -> None:
        self.closed = True
        if self.transport is not None:
            self.transport.abort()

    async def exchange(self, method: str, data: bytes, timeout: float | None) -> tuple[httpx.Response, bool]:
        if self.closed:
            raise httpx.ConnectError("The connection was closed before the request was sent.")
        loop = asyncio.get_running_loop()
        self._reader = reader = ResponseReader(method)
        self._answer = answer = loop.create_future()
        self._last_read = time.monotonic()
        timer: asyncio.TimerHandle | None = None

        def check() -> None:
            nonlocal timer
            left = self._last_read + (timeout or 0.0) - time.monotonic()
            if left > 0:
                timer = loop.call_later(left, check)
            elif not answer.done():
                answer.set_exception(httpx.ReadTimeout("The server did not answer in time."))

        if timeout is not None:
            timer = loop.call_later(timeout, check)
        try:
            self.transport.write(data)  # type: ignore[union-attr]
            response = await answer
        except BaseException:
            self.abort()
            raise
        finally:
            if timer is not None:
                timer.cancel()
            self._reader = self._answer = None
        return response, reader.keep_alive and not self.closed


class AsyncConnections:
    def __init__(self, origin: Origin) -> None:
        self._origin = origin
        self._loop: asyncio.AbstractEventLoop | None = None
        self._idle: list[_Connection] = []
        self._slots = asyncio.Semaphore(MAX_CONNECTIONS)

    async def request(self, method: str, data: bytes, timeout: float | None) -> httpx.Response:
        loop = asyncio.get_running_loop()
        if loop is not self._loop:
            self._loop = loop
            self._idle = []
            self._slots = asyncio.Semaphore(MAX_CONNECTIONS)
        slots = self._slots
        if slots.locked():
            try:
                await asyncio.wait_for(slots.acquire(), timeout)
            except asyncio.TimeoutError:
                raise httpx.PoolTimeout("No connection became free in time.") from None
        else:
            await slots.acquire()
        try:
            connection = self._take() or await self._connect(loop, timeout)
            response, reusable = await connection.exchange(method, data, timeout)
            if reusable and len(self._idle) < MAX_IDLE and self._loop is loop:
                connection.idle_since = time.monotonic()
                self._idle.append(connection)
            else:
                connection.abort()
            return response
        finally:
            slots.release()

    def _take(self) -> _Connection | None:
        oldest = time.monotonic() - IDLE_SECONDS
        while self._idle:
            connection = self._idle.pop()
            if connection.closed:
                continue
            if connection.idle_since >= oldest:
                while self._idle and (self._idle[0].closed or self._idle[0].idle_since < oldest):
                    self._idle.pop(0).abort()
                return connection
            connection.abort()
        return None

    async def _connect(self, loop: asyncio.AbstractEventLoop, timeout: float | None) -> _Connection:
        origin = self._origin
        try:
            _, connection = await asyncio.wait_for(
                loop.create_connection(
                    _Connection,
                    origin.host,
                    origin.port,
                    ssl=origin.tls,
                    server_hostname=origin.host if origin.tls is not None else None,
                    happy_eyeballs_delay=0.25,
                ),
                timeout,
            )
        except asyncio.TimeoutError:
            raise httpx.ConnectTimeout("The connection was not ready in time.") from None
        except (OSError, ssl.SSLError) as exc:
            raise httpx.ConnectError(str(exc)) from exc
        return connection

    def close(self) -> None:
        idle, self._idle = self._idle, []
        for connection in idle:
            if not connection.closed and self._loop is not None and not self._loop.is_closed():
                connection.abort()


class SyncConnections:
    def __init__(self, origin: Origin) -> None:
        self._origin = origin
        self._lock = threading.Lock()
        self._idle: list[tuple[socket.socket, float]] = []
        self._slots = threading.BoundedSemaphore(MAX_CONNECTIONS)

    def request(self, method: str, data: bytes, timeout: float | None) -> httpx.Response:
        if not self._slots.acquire(timeout=timeout):
            raise httpx.PoolTimeout("No connection became free in time.")
        try:
            connection = self._take() or self._connect(timeout)
            try:
                response, reusable = self._exchange(connection, method, data, timeout)
            except BaseException:
                connection.close()
                raise
            if reusable:
                with self._lock:
                    if len(self._idle) < MAX_IDLE:
                        self._idle.append((connection, time.monotonic()))
                        return response
            connection.close()
            return response
        finally:
            self._slots.release()

    def _take(self) -> socket.socket | None:
        while True:
            with self._lock:
                if not self._idle:
                    return None
                connection, since = self._idle.pop()
            if time.monotonic() - since < IDLE_SECONDS and not _is_readable(connection):
                return connection
            connection.close()

    def _connect(self, timeout: float | None) -> socket.socket:
        origin = self._origin
        try:
            connection = socket.create_connection((origin.host, origin.port), timeout)
            try:
                connection.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                return connection if origin.tls is None else origin.tls.wrap_socket(connection, server_hostname=origin.host)
            except BaseException:
                connection.close()
                raise
        except (TimeoutError, socket.timeout):
            raise httpx.ConnectTimeout("The connection was not ready in time.") from None
        except (OSError, ssl.SSLError) as exc:
            raise httpx.ConnectError(str(exc)) from exc

    @staticmethod
    def _exchange(connection: socket.socket, method: str, data: bytes, timeout: float | None) -> tuple[httpx.Response, bool]:
        connection.settimeout(timeout)
        reader = ResponseReader(method)
        try:
            connection.sendall(data)
        except (TimeoutError, socket.timeout):
            raise httpx.WriteTimeout("The request was not sent in time.") from None
        except OSError as exc:
            raise httpx.WriteError(str(exc)) from exc
        try:
            while not reader.done:
                part = connection.recv(_READ_BYTES)
                if part:
                    reader.feed(part)
                elif not reader.end():
                    raise httpx.RemoteProtocolError("The server closed the connection before it answered.")
        except (TimeoutError, socket.timeout):
            raise httpx.ReadTimeout("The server did not answer in time.") from None
        except OSError as exc:
            raise httpx.ReadError(str(exc)) from exc
        return reader.response(), reader.keep_alive

    def close(self) -> None:
        with self._lock:
            idle, self._idle = self._idle, []
        for connection, _ in idle:
            connection.close()


def _is_readable(connection: socket.socket) -> bool:
    if hasattr(select, "poll"):
        poller = select.poll()
        poller.register(connection, select.POLLIN)
        return bool(poller.poll(0))
    return bool(select.select([connection], [], [], 0)[0])


def open_connections(client: Any, url: httpx.URL) -> AsyncConnections | SyncConnections | None:
    proxies = getproxies()
    if url.userinfo or ((proxies.get(url.scheme) or proxies.get("all")) and not proxy_bypass(url.host)):
        return None
    origin = Origin(url)
    return AsyncConnections(origin) if isinstance(client, httpx.AsyncClient) else SyncConnections(origin)
