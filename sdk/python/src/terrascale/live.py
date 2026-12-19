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


@dataclass(frozen=True)
class QuerySnapshot:
    items: list[StoredDocument]
    total: int | None = None


@dataclass(frozen=True)
class LiveTarget:
    path: str
    collection: str


@dataclass(frozen=True)
class _SseEvent:
    event: str
    data: str
    retry_seconds: float | None


@dataclass(frozen=True)
class _Reconnect:
    delay_seconds: float | None


class _SseDecoder:
    def __init__(self) -> None:
        self._event = ""
        self._data: list[str] = []
        self._retry: float | None = None

    def feed(self, line: str) -> _SseEvent | None:
        if line == "":
            if not self._data and not self._event:
                return None
            event = _SseEvent(self._event or "message", "\n".join(self._data), self._retry)
            self._event = ""
            self._data = []
            self._retry = None
            return event
        if line.startswith(":"):
            return None
        name, sep, value = line.partition(":")
        if sep and value.startswith(" "):
            value = value[1:]
        if name == "event":
            self._event = value
        elif name == "data":
            self._data.append(value)
        elif name == "retry" and value.isascii() and value.isdigit():
            self._retry = int(value) / 1000.0
        return None


def watch_body(target: LiveTarget, request: Mapping[str, Any]) -> dict[str, Any]:
    query = {"collection": target.collection, **request}
    return {"snapshots": True, "queries": {WATCH_ALIAS: query}}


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
    if not isinstance(put, list) or not all(isinstance(row, dict) for row in put):
        raise TerraScaleError("parse", "parse_error", 'Live snapshot "put" must be an array of documents.')
    total = entry.get("total")
    if total is not None and (isinstance(total, bool) or not isinstance(total, int)):
        raise TerraScaleError("parse", "parse_error", 'Live snapshot "total" must be an integer.')
    return QuerySnapshot([StoredDocument.from_dict(row) for row in put], total)


def _text(payload: Mapping[str, Any], key: str, fallback: str) -> str:
    value = payload.get(key)
    return value if isinstance(value, str) and value else fallback


def _handle(event: _SseEvent) -> QuerySnapshot | _Reconnect | None:
    if event.event == "live":
        return _snapshot(_parse_payload(event))
    if event.event == "shutdown":
        return _Reconnect(event.retry_seconds)
    if event.event == "error":
        payload = _parse_payload(event)
        code = _text(payload, "code", "live_query_error")
        raise TerraScaleError("live", code, _text(payload, "message", "The live query failed."), retryable=False)
    if event.event == "revoked":
        reason = _text(_parse_payload(event), "reason", "revoked")
        raise TerraScaleError("live", reason, f"The live query was revoked: {reason}.", retryable=False)
    if event.event == "closed":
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
                    decoder = _SseDecoder()
                    for line in response.iter_lines():
                        event = decoder.feed(line)
                        if event is None:
                            continue
                        outcome = _handle(event)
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
                    decoder = _SseDecoder()
                    async for line in response.aiter_lines():
                        event = decoder.feed(line)
                        if event is None:
                            continue
                        outcome = _handle(event)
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
