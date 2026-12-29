from __future__ import annotations

import asyncio
import time
from collections import deque
from collections.abc import Callable
from typing import TYPE_CHECKING

from .errors import TerraScaleError
from .queue_consume import (
    _EXTEND_RETRY_SECONDS,
    _MAX_BACKOFF_SECONDS,
    _MIN_BACKOFF_SECONDS,
    _MIN_EXTEND_INTERVAL_SECONDS,
    AsyncQueueHandler,
    QueueDecision,
    RetryDelayFn,
    _Counters,
    _extend_delay_seconds,
    _LeaseEntry,
    _parse_decision,
    _report,
    _retry_delay_for,
    _validate_consume_options,
)
from .queue_models import (
    CODE_LEASE_LOST,
    DEFAULT_CONSUME_WAIT_MS,
    MAX_QUEUE_ACK_BATCH,
    MAX_QUEUE_RECEIVE,
    QueueConsumeSummary,
    truncate_error_text,
)

if TYPE_CHECKING:
    from .queue import AsyncQueueHandle, AsyncQueueMessage


class _AsyncLeaseExtender:
    def __init__(
        self,
        queue: AsyncQueueHandle,
        visibility_seconds: int | None,
        counters: _Counters,
        on_error: Callable[[TerraScaleError], None] | None,
    ) -> None:
        self._queue = queue
        self._visibility_seconds = visibility_seconds
        self._counters = counters
        self._on_error = on_error
        self._entries: dict[int, _LeaseEntry] = {}
        self._seq = 0
        self._stopped = False
        self._task: asyncio.Task[None] | None = None
        self._sweep_interval = min(0.25, max(_MIN_EXTEND_INTERVAL_SECONDS, (visibility_seconds or 30) / 2.0) / 2.0)

    def register(self, message: AsyncQueueMessage) -> _LeaseEntry:
        entry = _LeaseEntry(message.id, message.lease, message.expires_at)
        self._seq += 1
        self._entries[self._seq] = entry
        if self._task is None:
            self._task = asyncio.create_task(self._loop())
        return entry

    async def close(self) -> None:
        self._stopped = True
        if self._task is not None:
            self._task.cancel()
            try:
                await self._task
            except asyncio.CancelledError:
                pass

    async def _loop(self) -> None:
        while not self._stopped:
            await asyncio.sleep(self._sweep_interval)
            if not self._entries:
                continue
            now = time.monotonic()
            done_keys: list[int] = []
            due: list[_LeaseEntry] = []
            for key, entry in self._entries.items():
                if entry.done or entry.lost:
                    done_keys.append(key)
                    continue
                if entry.next_extend_at == 0.0:
                    entry.next_extend_at = now + _extend_delay_seconds(entry.expires_at)
                if now >= entry.next_extend_at:
                    due.append(entry)
            for key in done_keys:
                del self._entries[key]
            for entry in due:
                if entry.done or entry.lost:
                    continue
                try:
                    res = await self._queue.extend(
                        entry.msg_id,
                        entry.lease,
                        visibility_seconds=self._visibility_seconds,
                    )
                except TerraScaleError as exc:
                    if exc.code == CODE_LEASE_LOST:
                        entry.lost = True
                        self._counters.lease_lost += 1
                        continue
                    _report(self._on_error, exc)
                    entry.next_extend_at = time.monotonic() + _EXTEND_RETRY_SECONDS
                else:
                    if entry.done:
                        continue
                    entry.expires_at = res.expires_at or ""
                    entry.next_extend_at = time.monotonic() + _extend_delay_seconds(res.expires_at)


class _AsyncBatchAcker:
    def __init__(
        self,
        queue: AsyncQueueHandle,
        counters: _Counters,
        on_error: Callable[[TerraScaleError], None] | None,
    ) -> None:
        self._queue = queue
        self._counters = counters
        self._on_error = on_error
        self._pending: deque[tuple[str, str]] = deque()
        self._wake = asyncio.Event()
        self._stopping = False
        self._task = asyncio.create_task(self._loop())

    def enqueue(self, msg_id: str, lease: str) -> None:
        self._pending.append((msg_id, lease))
        self._wake.set()

    async def flush_and_close(self) -> None:
        self._stopping = True
        self._wake.set()
        await asyncio.shield(self._task)

    async def flush_remaining_quietly(self) -> None:
        self._stopping = True
        self._wake.set()
        while self._pending:
            batch = self._drain()
            try:
                result = await self._queue._ack_batch_pairs(batch)
            except TerraScaleError as exc:
                if exc.code == CODE_LEASE_LOST:
                    self._counters.lease_lost += len(batch)
                else:
                    _report(self._on_error, exc)
            else:
                self._counters.acknowledged += result.acknowledged
                self._counters.lease_lost += len(result.lost)

    def _drain(self) -> list[tuple[str, str]]:
        limit = min(len(self._pending), MAX_QUEUE_ACK_BATCH)
        return [self._pending.popleft() for _ in range(limit)]

    async def _loop(self) -> None:
        while True:
            if not self._pending:
                if self._stopping:
                    return
                self._wake.clear()
                await self._wake.wait()
                continue
            batch = self._drain()
            try:
                result = await self._queue._ack_batch_pairs(batch)
            except TerraScaleError as exc:
                if exc.code == CODE_LEASE_LOST:
                    self._counters.lease_lost += len(batch)
                else:
                    _report(self._on_error, exc)
                continue
            self._counters.acknowledged += result.acknowledged
            self._counters.lease_lost += len(result.lost)


async def _retry_async(
    queue: AsyncQueueHandle,
    message: AsyncQueueMessage,
    delay_ms: int,
    error_text: str | None,
    counters: _Counters,
    on_error: Callable[[TerraScaleError], None] | None,
) -> None:
    try:
        await queue.retry(message.id, message.lease, delay_ms=delay_ms if delay_ms > 0 else None, error=error_text)
    except TerraScaleError as exc:
        if exc.code == CODE_LEASE_LOST:
            counters.lease_lost += 1
        else:
            _report(on_error, exc)
    else:
        counters.retried += 1


async def _handle_async(
    queue: AsyncQueueHandle,
    handler: AsyncQueueHandler,
    message: AsyncQueueMessage,
    counters: _Counters,
    acker: _AsyncBatchAcker | None,
    extender: _AsyncLeaseExtender | None,
    retry_delay_ms: int | RetryDelayFn | None,
    on_error: Callable[[TerraScaleError], None] | None,
    on_handler_error: Callable[[Exception, AsyncQueueMessage], None] | None,
) -> None:
    entry = extender.register(message) if extender is not None else None
    decision: QueueDecision = None
    cause: Exception | None = None
    try:
        decision = await handler(message)
    except Exception as exc:
        cause = exc
    finally:
        if entry is not None:
            entry.done = True
    if entry is not None and entry.lost:
        if cause is not None:
            counters.failed += 1
            if on_handler_error is not None:
                on_handler_error(cause, message)
        return
    if cause is not None:
        counters.failed += 1
        if on_handler_error is not None:
            on_handler_error(cause, message)
        delay = _retry_delay_for(retry_delay_ms, message, cause)
        await _retry_async(queue, message, delay, truncate_error_text(str(cause)), counters, on_error)
        return
    should_retry, delay = _parse_decision(decision)
    if should_retry:
        await _retry_async(queue, message, delay, None, counters, on_error)
        return
    if acker is not None:
        acker.enqueue(message.id, message.lease)
    else:
        try:
            result = await queue._ack_batch_pairs([(message.id, message.lease)])
        except TerraScaleError as exc:
            if exc.code == CODE_LEASE_LOST:
                counters.lease_lost += 1
            else:
                _report(on_error, exc)
        else:
            counters.acknowledged += result.acknowledged
            counters.lease_lost += len(result.lost)


async def _receive_with_stop(
    queue: AsyncQueueHandle,
    room: int,
    wait_ms: int,
    visibility_seconds: int | None,
    stop_event: asyncio.Event | None,
) -> list[AsyncQueueMessage] | None:
    if stop_event is None:
        return await queue.receive(limit=room, wait_ms=wait_ms, visibility_seconds=visibility_seconds)
    if stop_event.is_set():
        return None
    recv_task = asyncio.create_task(queue.receive(limit=room, wait_ms=wait_ms, visibility_seconds=visibility_seconds))
    stop_task = asyncio.create_task(stop_event.wait())
    try:
        done, pending = await asyncio.wait({recv_task, stop_task}, return_when=asyncio.FIRST_COMPLETED)
        for task in pending:
            task.cancel()
        if pending:
            await asyncio.gather(*pending, return_exceptions=True)
        if stop_task in done and recv_task not in done:
            return None
        return recv_task.result()
    except asyncio.CancelledError:
        recv_task.cancel()
        stop_task.cancel()
        await asyncio.gather(recv_task, stop_task, return_exceptions=True)
        raise


async def consume_queue_async(
    queue: AsyncQueueHandle,
    handler: AsyncQueueHandler,
    *,
    concurrency: int = 1,
    wait_ms: int = DEFAULT_CONSUME_WAIT_MS,
    visibility_seconds: int | None = None,
    auto_extend: bool = True,
    max_messages: int | None = None,
    retry_delay_ms: int | RetryDelayFn | None = None,
    stop_event: asyncio.Event | None = None,
    on_error: Callable[[TerraScaleError], None] | None = None,
    on_handler_error: Callable[[Exception, AsyncQueueMessage], None] | None = None,
) -> QueueConsumeSummary:
    _validate_consume_options(concurrency, wait_ms, visibility_seconds, max_messages)
    counters = _Counters()
    extender = _AsyncLeaseExtender(queue, visibility_seconds, counters, on_error) if auto_extend else None
    acker = _AsyncBatchAcker(queue, counters, on_error) if concurrency > 1 else None
    running: set[asyncio.Task[None]] = set()
    backoff = _MIN_BACKOFF_SECONDS
    limit_total = max_messages if max_messages is not None else -1
    failure: TerraScaleError | None = None
    cancelled = False

    try:
        while stop_event is None or not stop_event.is_set():
            if limit_total >= 0 and counters.received >= limit_total:
                break
            if len(running) >= concurrency:
                await asyncio.wait(running, return_when=asyncio.FIRST_COMPLETED)
                continue
            room = concurrency - len(running)
            if limit_total >= 0:
                room = min(room, limit_total - counters.received)
            room = min(room, MAX_QUEUE_RECEIVE)
            try:
                messages = await _receive_with_stop(queue, room, wait_ms, visibility_seconds, stop_event)
            except TerraScaleError as exc:
                if stop_event is not None and stop_event.is_set():
                    break
                if not exc.retryable:
                    failure = exc
                    break
                _report(on_error, exc)
                pause_for = max(backoff, exc.retry_after_seconds or 0.0)
                backoff = min(_MAX_BACKOFF_SECONDS, backoff * 2.0)
                if stop_event is not None:
                    try:
                        await asyncio.wait_for(stop_event.wait(), timeout=pause_for)
                        break
                    except asyncio.TimeoutError:
                        continue
                await asyncio.sleep(pause_for)
                continue
            if messages is None:
                break
            backoff = _MIN_BACKOFF_SECONDS
            for msg in messages:
                counters.received += 1
                if concurrency == 1:
                    await _handle_async(
                        queue,
                        handler,
                        msg,
                        counters,
                        None,
                        extender,
                        retry_delay_ms,
                        on_error,
                        on_handler_error,
                    )
                else:
                    task = asyncio.create_task(
                        _handle_async(
                            queue,
                            handler,
                            msg,
                            counters,
                            acker,
                            extender,
                            retry_delay_ms,
                            on_error,
                            on_handler_error,
                        )
                    )
                    running.add(task)
                    task.add_done_callback(running.discard)
    except asyncio.CancelledError:
        cancelled = True
        for task in list(running):
            task.cancel()
        if running:
            await asyncio.gather(*running, return_exceptions=True)
        raise
    finally:
        if not cancelled and running:
            await asyncio.gather(*running, return_exceptions=True)
        if extender is not None:
            await extender.close()
        if acker is not None:
            if cancelled:
                try:
                    await asyncio.shield(acker.flush_and_close())
                except BaseException:
                    await acker.flush_remaining_quietly()
            else:
                await acker.flush_and_close()
    if failure is not None:
        raise failure
    return counters.snapshot()
