from __future__ import annotations

import asyncio
import json
import random
import socket
import threading
from collections.abc import AsyncGenerator, AsyncIterator, Generator, Iterator, Mapping
from dataclasses import dataclass
from types import TracebackType
from typing import Any, final

import httpx

from .errors import REQUEST_ID_HEADER, TerraScaleError
from .models import StoredDocument
from .transport import AsyncTransport, RequestOptions, SyncTransport

WATCH_ALIAS = "watch"
EVENT_STREAM_MEDIA_TYPE = "text/event-stream"
MAX_RECONNECT_ATTEMPTS = 8
_RECONNECT_BASE_SECONDS = 0.25
_RECONNECT_MAX_SECONDS = 10.0


@dataclass(frozen=True, slots=True)
class QuerySnapshot:
    items: list[StoredDocument]
    total: int | None = None


@dataclass(frozen=True, slots=True)
class LiveTarget:
    path: str
    collection: str


@dataclass(frozen=True, slots=True)
class _SseEvent:
    event: str
    data: str
    retry_seconds: float | None


@dataclass(frozen=True, slots=True)
class _Reconnect:
    delay_seconds: float | None


class _SseDecoder:
    __slots__ = ("_event", "_data_first", "_data_extra", "_retry")

    def __init__(self) -> None:
        self._event = ""
        self._data_first: str | None = None
        self._data_extra: list[str] | None = None
        self._retry: float | None = None

    def feed(self, line: str) -> _SseEvent | None:
        if not line:
            first = self._data_first
            ev = self._event
            if first is None and not ev:
                return None
            extra = self._data_extra
            if extra is not None:
                data = "\n".join(extra)
                self._data_extra = None
            else:
                data = "" if first is None else first
            event = _SseEvent(ev or "message", data, self._retry)
            self._event = ""
            self._data_first = None
            self._retry = None
            return event
        if line[0] == ":":
            return None
        name, sep, value = line.partition(":")
        if sep and value and value[0] == " ":
            value = value[1:]
        if name == "event":
            self._event = value
        elif name == "data":
            first = self._data_first
            if first is None:
                self._data_first = value
            else:
                extra = self._data_extra
                if extra is None:
                    self._data_extra = [first, value]
                else:
                    extra.append(value)
        elif name == "retry" and value.isascii() and value.isdigit():
            self._retry = int(value) / 1000.0
        return None


class _SseByteDecoder:
    __slots__ = ("_buf", "_event", "_data_first", "_data_extra", "_retry")

    def __init__(self) -> None:
        self._buf = b""
        self._event = b""
        self._data_first: bytes | None = None
        self._data_extra: list[bytes] | None = None
        self._retry: float | None = None

    def feed(self, chunk: bytes) -> list[tuple[bytes, bytes, float | None]]:
        if not chunk:
            return []
        buf = self._buf + chunk if self._buf else chunk
        if b"\n" not in buf:
            self._buf = buf
            return []
        lines = buf.split(b"\n")
        self._buf = lines.pop()
        events: list[tuple[bytes, bytes, float | None]] = []
        event_name = self._event
        data_first = self._data_first
        data_extra = self._data_extra
        retry = self._retry
        for line in lines:
            if line and line[-1] == 13:
                line = line[:-1]
            if not line:
                if data_first is not None or event_name:
                    if data_extra is not None:
                        data = b"\n".join(data_extra)
                        data_extra = None
                    else:
                        data = b"" if data_first is None else data_first
                    events.append((event_name or b"message", data, retry))
                    event_name = b""
                    data_first = None
                    retry = None
            elif line.startswith(b"data: "):
                val = line[6:]
                if data_first is None:
                    data_first = val
                elif data_extra is None:
                    data_extra = [data_first, val]
                else:
                    data_extra.append(val)
            elif line.startswith(b"event: "):
                event_name = line[7:]
            elif line[0] == 58:
                continue
            else:
                name, sep, value = line.partition(b":")
                if sep and value and value[0] == 32:
                    value = value[1:]
                if name == b"data":
                    if data_first is None:
                        data_first = value
                    elif data_extra is None:
                        data_extra = [data_first, value]
                    else:
                        data_extra.append(value)
                elif name == b"event":
                    event_name = value
                elif name == b"retry" and value.isdigit():
                    retry = int(value) / 1000.0
        self._event = event_name
        self._data_first = data_first
        self._data_extra = data_extra
        self._retry = retry
        return events


def watch_body(target: LiveTarget, request: Mapping[str, Any]) -> dict[str, Any]:
    query = {"collection": target.collection, **request}
    return {"snapshots": True, "queries": {WATCH_ALIAS: query}}


def _parse_payload_bytes(event_name: str, data: bytes) -> dict[str, Any]:
    try:
        payload = json.loads(data) if data else {}
    except (ValueError, UnicodeDecodeError) as exc:
        raise TerraScaleError("parse", "invalid_json", f"Live {event_name} event carried invalid JSON: {exc}") from exc
    if not isinstance(payload, dict):
        raise TerraScaleError("parse", "parse_error", f"Live {event_name} event must carry a JSON object.")
    return payload


def _parse_payload(event: _SseEvent) -> dict[str, Any]:
    try:
        payload = json.loads(event.data) if event.data else {}
    except ValueError as exc:
        raise TerraScaleError("parse", "invalid_json", f"Live {event.event} event carried invalid JSON: {exc}") from exc
    if not isinstance(payload, dict):
        raise TerraScaleError("parse", "parse_error", f"Live {event.event} event must carry a JSON object.")
    return payload


def _snapshot(payload: Mapping[str, Any]) -> QuerySnapshot | None:
    queries = payload.get("q")
    if queries is None:
        return None
    if not isinstance(queries, dict):
        raise TerraScaleError("parse", "parse_error", 'Live frame "q" must be a JSON object.')
    entry = queries.get(WATCH_ALIAS)
    if entry is None:
        return None
    if not isinstance(entry, dict):
        raise TerraScaleError("parse", "parse_error", "Live query result must be a JSON object.")
    if entry.get("reset") is not True:
        raise TerraScaleError(
            "parse",
            "live_delta_unsupported",
            "The server sent an incremental live update; watch() requires full snapshots.",
        )
    put = entry.get("put", [])
    if type(put) is not list and not isinstance(put, list):
        raise TerraScaleError("parse", "parse_error", 'Live snapshot "put" must be an array of documents.')
    items: list[StoredDocument] = []
    append = items.append
    doc_cls = StoredDocument
    for row in put:
        if type(row) is not dict and not isinstance(row, dict):
            raise TerraScaleError("parse", "parse_error", 'Live snapshot "put" must be an array of documents.')
        data = row.get("data")
        doc_id = row.get("id", "")
        created_at = row.get("createdAt", "")
        updated_at = row.get("updatedAt", "")
        append(
            doc_cls(
                doc_id if type(doc_id) is str else str(doc_id),
                created_at if type(created_at) is str else str(created_at),
                updated_at if type(updated_at) is str else str(updated_at),
                data.copy() if type(data) is dict else (dict(data) if isinstance(data, dict) else {}),
            )
        )
    total = entry.get("total")
    if total is not None and (isinstance(total, bool) or not isinstance(total, int)):
        raise TerraScaleError("parse", "parse_error", 'Live snapshot "total" must be an integer.')
    return QuerySnapshot(items, total)


def _text(payload: Mapping[str, Any], key: str, fallback: str) -> str:
    value = payload.get(key)
    return value if isinstance(value, str) and value else fallback


def _handle_bytes(event_name: bytes, data: bytes, retry_seconds: float | None) -> QuerySnapshot | _Reconnect | None:
    if event_name == b"live":
        return _snapshot(_parse_payload_bytes("live", data))
    if event_name == b"shutdown":
        return _Reconnect(retry_seconds)
    if event_name == b"error":
        payload = _parse_payload_bytes("error", data)
        code = _text(payload, "code", "live_query_error")
        raise TerraScaleError("live", code, _text(payload, "message", "The live query failed."), retryable=False)
    if event_name == b"revoked":
        reason = _text(_parse_payload_bytes("revoked", data), "reason", "revoked")
        raise TerraScaleError("live", reason, f"The live query was revoked: {reason}.", retryable=False)
    if event_name == b"closed":
        reason = _text(_parse_payload_bytes("closed", data), "reason", "closed")
        raise TerraScaleError("live", reason, f"The server closed the live query: {reason}.", retryable=False)
    return None


def _handle(event: _SseEvent) -> QuerySnapshot | _Reconnect | None:
    ev = event.event
    if ev == "live":
        return _snapshot(_parse_payload(event))
    if ev == "shutdown":
        return _Reconnect(event.retry_seconds)
    if ev == "error":
        payload = _parse_payload(event)
        code = _text(payload, "code", "live_query_error")
        raise TerraScaleError("live", code, _text(payload, "message", "The live query failed."), retryable=False)
    if ev == "revoked":
        reason = _text(_parse_payload(event), "reason", "revoked")
        raise TerraScaleError("live", reason, f"The live query was revoked: {reason}.", retryable=False)
    if ev == "closed":
        reason = _text(_parse_payload(event), "reason", "closed")
        raise TerraScaleError("live", reason, f"The server closed the live query: {reason}.", retryable=False)
    return None


def _require_event_stream(response: httpx.Response) -> None:
    media_type = response.headers.get("content-type", "").split(";", 1)[0].strip().lower()
    if media_type == EVENT_STREAM_MEDIA_TYPE:
        return
    shown = media_type or "no content type"
    raise TerraScaleError(
        "parse",
        "invalid_content_type",
        f"The live query endpoint answered HTTP {response.status_code} with {shown} instead of {EVENT_STREAM_MEDIA_TYPE}.",
        status=response.status_code,
        request_id=response.headers.get(REQUEST_ID_HEADER),
        retryable=False,
    )


def _dedicated_connection(response: httpx.Response) -> bool:
    return response.http_version.upper() in ("HTTP/1.1", "HTTP/1.0")


def _interrupt_read(response: httpx.Response | None) -> None:
    if response is None or not _dedicated_connection(response):
        return
    get_extra_info = getattr(response.extensions.get("network_stream"), "get_extra_info", None)
    sock = get_extra_info("socket") if callable(get_extra_info) else None
    if not isinstance(sock, socket.socket):
        return
    try:
        socket.socket.shutdown(sock, socket.SHUT_RDWR)
    except OSError:
        pass


def _reconnectable(error: TerraScaleError) -> bool:
    if error.kind in ("network", "timeout"):
        return True
    return error.kind == "http" and error.retryable


def _backoff_seconds(failures: int, hint: float | None) -> float:
    if hint is not None:
        return min(max(float(hint), 0.0), _RECONNECT_MAX_SECONDS)
    cap = min(_RECONNECT_MAX_SECONDS, _RECONNECT_BASE_SECONDS * (1 << min(max(failures - 1, 0), 16)))
    return cap / 2 + random.random() * cap / 2


def _exhausted(failures: int, last: TerraScaleError | None) -> TerraScaleError:
    detail = f": {last.message}" if last is not None else ""
    return TerraScaleError(
        "network",
        "live_disconnected",
        f"The live query could not reconnect after {failures} attempts{detail}",
        status=None if last is None else last.status,
        request_id=None if last is None else last.request_id,
        retryable=False,
    )


@final
class QueryWatch(Iterator[QuerySnapshot]):
    __slots__ = ("_transport", "_path", "_body", "_options", "_closed", "_stop", "_response", "_snapshots", "_last_live_bytes", "_last_snapshot")

    def __init__(
        self,
        transport: SyncTransport,
        target: LiveTarget,
        request: Mapping[str, Any],
        options: RequestOptions | None = None,
    ) -> None:
        self._transport = transport
        self._path = target.path
        self._body = watch_body(target, request)
        self._options = options
        self._closed = False
        self._stop = threading.Event()
        self._response: httpx.Response | None = None
        self._last_live_bytes: bytes | None = None
        self._last_snapshot: QuerySnapshot | None = None
        self._snapshots = self._run()

    @property
    def closed(self) -> bool:
        return self._closed

    def __iter__(self) -> QueryWatch:
        return self

    def __next__(self) -> QuerySnapshot:
        if self._closed:
            raise StopIteration
        return next(self._snapshots)

    def __enter__(self) -> QueryWatch:
        return self

    def __exit__(
        self,
        exc_type: type[BaseException] | None,
        exc: BaseException | None,
        traceback: TracebackType | None,
    ) -> None:
        self.close()

    def close(self) -> None:
        if self._closed:
            return
        self._finish()
        try:
            self._snapshots.close()
        except ValueError:
            _interrupt_read(self._response)

    def _finish(self) -> None:
        self._closed = True
        self._stop.set()

    def _run(self) -> Generator[QuerySnapshot, None, None]:
        try:
            yield from self._stream_snapshots()
        finally:
            self._finish()

    def _stream_snapshots(self) -> Generator[QuerySnapshot, None, None]:
        failures = 0
        last: TerraScaleError | None = None
        while not self._closed:
            hint: float | None = None
            count_failure = True
            try:
                with self._transport.stream(self._path, json_body=self._body, options=self._options) as response:
                    self._response = response
                    if self._closed:
                        return
                    _require_event_stream(response)
                    decoder = _SseByteDecoder()
                    for chunk in response.iter_bytes():
                        for ev_name, ev_data, ev_retry in decoder.feed(chunk):
                            if ev_name == b"live" and ev_data == self._last_live_bytes and self._last_snapshot is not None:
                                outcome: QuerySnapshot | _Reconnect | None = self._last_snapshot
                            else:
                                outcome = _handle_bytes(ev_name, ev_data, ev_retry)
                                if ev_name == b"live" and isinstance(outcome, QuerySnapshot):
                                    self._last_live_bytes = ev_data
                                    self._last_snapshot = outcome
                            if self._closed:
                                return
                            if isinstance(outcome, QuerySnapshot):
                                failures = 0
                                last = None
                                yield outcome
                            elif isinstance(outcome, _Reconnect):
                                hint = outcome.delay_seconds
                                count_failure = False
                                break
                        else:
                            continue
                        break
            except TerraScaleError as error:
                if self._closed:
                    return
                if not _reconnectable(error):
                    raise
                last = error
                hint = error.retry_after_seconds
            except (httpx.HTTPError, httpx.StreamError) as exc:
                if self._closed:
                    return
                last = TerraScaleError("network", "network_error", f"The live stream was interrupted: {exc}")
            finally:
                self._response = None
            if self._closed:
                return
            if count_failure:
                failures += 1
                if failures > MAX_RECONNECT_ATTEMPTS:
                    raise _exhausted(failures - 1, last)
            if self._stop.wait(_backoff_seconds(failures, hint)):
                return


@final
class AsyncQueryWatch(AsyncIterator[QuerySnapshot]):
    __slots__ = ("_transport", "_path", "_body", "_options", "_closed", "_stop", "_response", "_snapshots", "_last_live_bytes", "_last_snapshot")

    def __init__(
        self,
        transport: AsyncTransport,
        target: LiveTarget,
        request: Mapping[str, Any],
        options: RequestOptions | None = None,
    ) -> None:
        self._transport = transport
        self._path = target.path
        self._body = watch_body(target, request)
        self._options = options
        self._closed = False
        self._stop: asyncio.Event | None = None
        self._response: httpx.Response | None = None
        self._last_live_bytes: bytes | None = None
        self._last_snapshot: QuerySnapshot | None = None
        self._snapshots = self._run()

    @property
    def closed(self) -> bool:
        return self._closed

    def __aiter__(self) -> AsyncQueryWatch:
        return self

    async def __anext__(self) -> QuerySnapshot:
        if self._closed:
            raise StopAsyncIteration
        return await self._snapshots.__anext__()

    async def __aenter__(self) -> AsyncQueryWatch:
        return self

    async def __aexit__(
        self,
        exc_type: type[BaseException] | None,
        exc: BaseException | None,
        traceback: TracebackType | None,
    ) -> None:
        await self.aclose()

    async def aclose(self) -> None:
        if self._closed:
            return
        self._finish()
        try:
            await self._snapshots.aclose()
        except RuntimeError:
            response = self._response
            if response is not None and _dedicated_connection(response):
                await response.aclose()

    def _finish(self) -> None:
        self._closed = True
        if self._stop is not None:
            self._stop.set()

    async def _wait(self, delay: float) -> bool:
        if self._stop is None:
            self._stop = asyncio.Event()
        try:
            await asyncio.wait_for(self._stop.wait(), timeout=delay)
        except asyncio.TimeoutError:
            return self._closed
        return True

    async def _run(self) -> AsyncGenerator[QuerySnapshot, None]:
        snapshots = self._stream_snapshots()
        try:
            async for snapshot in snapshots:
                yield snapshot
        finally:
            self._finish()
            await snapshots.aclose()

    async def _stream_snapshots(self) -> AsyncGenerator[QuerySnapshot, None]:
        failures = 0
        last: TerraScaleError | None = None
        while not self._closed:
            hint: float | None = None
            count_failure = True
            try:
                async with self._transport.stream(self._path, json_body=self._body, options=self._options) as response:
                    self._response = response
                    if self._closed:
                        return
                    _require_event_stream(response)
                    decoder = _SseByteDecoder()
                    async for chunk in response.aiter_bytes():
                        for ev_name, ev_data, ev_retry in decoder.feed(chunk):
                            if ev_name == b"live" and ev_data == self._last_live_bytes and self._last_snapshot is not None:
                                outcome: QuerySnapshot | _Reconnect | None = self._last_snapshot
                            else:
                                outcome = _handle_bytes(ev_name, ev_data, ev_retry)
                                if ev_name == b"live" and isinstance(outcome, QuerySnapshot):
                                    self._last_live_bytes = ev_data
                                    self._last_snapshot = outcome
                            if self._closed:
                                return
                            if isinstance(outcome, QuerySnapshot):
                                failures = 0
                                last = None
                                yield outcome
                            elif isinstance(outcome, _Reconnect):
                                hint = outcome.delay_seconds
                                count_failure = False
                                break
                        else:
                            continue
                        break
            except TerraScaleError as error:
                if self._closed:
                    return
                if not _reconnectable(error):
                    raise
                last = error
                hint = error.retry_after_seconds
            except (httpx.HTTPError, httpx.StreamError) as exc:
                if self._closed:
                    return
                last = TerraScaleError("network", "network_error", f"The live stream was interrupted: {exc}")
            finally:
                self._response = None
            if self._closed:
                return
            if count_failure:
                failures += 1
                if failures > MAX_RECONNECT_ATTEMPTS:
                    raise _exhausted(failures - 1, last)
            if await self._wait(_backoff_seconds(failures, hint)):
                return
