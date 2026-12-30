from __future__ import annotations

import asyncio
import math
import sys
import time
from collections import deque
from collections.abc import Callable, Coroutine
from typing import TYPE_CHECKING, Any

from .errors import TerraScaleError
from .queue_consume import (
    _CONSUME_ACK_BATCH,
    _EXTEND_RETRY_SECONDS,
    _MAX_BACKOFF_SECONDS,
    _MAX_CONSUME_ACK_IN_FLIGHT,
    _is_transient_receive_error,
    _MAX_CONSUME_AHEAD,
    _MAX_CONSUME_RECEIVERS,
    _MIN_BACKOFF_SECONDS,
    _MIN_EXTEND_INTERVAL_SECONDS,
    AsyncQueueHandler,
    QueueDecision,
    RetryDelayFn,
    _capacity_for,
    _Counters,
    _extend_delay_seconds,
    _LeaseEntry,
    _observe_ns,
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


_MAX_STARTS_PER_TURN = 100
_STOP_GRACE_SECONDS = 2.0


def _start(loop: asyncio.AbstractEventLoop, work: Coroutine[Any, Any, None]) -> asyncio.Task[None]:
    if sys.version_info >= (3, 12):
        return asyncio.Task(work, loop=loop, eager_start=True)
    return loop.create_task(work)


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
                    if entry.done:
                        continue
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
        max_batch: int = MAX_QUEUE_ACK_BATCH,
    ) -> None:
        self._queue = queue
        self._counters = counters
        self._on_error = on_error
        self._max_batch = max_batch
        self._pending: deque[tuple[str, str]] = deque()
        self._in_flight = 0
        self._stopping = False
        self._tasks: set[asyncio.Task[None]] = set()
        self._idle_event = asyncio.Event()
        self._idle_event.set()

    def enqueue(self, msg_id: str, lease: str) -> None:
        self._pending.append((msg_id, lease))
        self._maybe_launch()

    def _maybe_launch(self) -> None:
        while self._pending and self._in_flight < _MAX_CONSUME_ACK_IN_FLIGHT:
            if self._in_flight > 0 and not self._stopping and len(self._pending) < _CONSUME_ACK_BATCH:
                break
            limit = min(len(self._pending), self._max_batch)
            batch = [self._pending.popleft() for _ in range(limit)]
            self._in_flight += 1
            self._idle_event.clear()
            task = asyncio.create_task(self._send(batch))
            self._tasks.add(task)
            task.add_done_callback(self._tasks.discard)

    async def _send(self, batch: list[tuple[str, str]]) -> None:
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
        finally:
            self._in_flight -= 1
            self._maybe_launch()
            if self._in_flight == 0 and not self._pending:
                self._idle_event.set()

    async def flush_and_close(self) -> None:
        self._stopping = True
        self._maybe_launch()
        while self._tasks or self._pending:
            if self._tasks:
                await asyncio.gather(*(asyncio.shield(t) for t in list(self._tasks)), return_exceptions=True)
            self._maybe_launch()

    async def flush_remaining_quietly(self) -> None:
        self._stopping = True
        for task in list(self._tasks):
            task.cancel()
        if self._tasks:
            await asyncio.gather(*self._tasks, return_exceptions=True)
        while self._pending:
            limit = min(len(self._pending), self._max_batch)
            batch = [self._pending.popleft() for _ in range(limit)]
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


async def _hand_back(queue: AsyncQueueHandle, messages: list[AsyncQueueMessage]) -> None:
    slots = asyncio.Semaphore(16)

    async def retry_one(message: AsyncQueueMessage) -> None:
        async with slots:
            try:
                await queue.retry(message.id, message.lease, delay_ms=0)
            except TerraScaleError:
                pass

    async def release_part(part: list[AsyncQueueMessage]) -> None:
        async with parts:
            try:
                await queue.release(part)
                return
            except TerraScaleError as exc:
                if exc.status not in (404, 405):
                    return
            await asyncio.gather(*(retry_one(message) for message in part))

    parts = asyncio.Semaphore(4)
    starts = range(0, len(messages), MAX_QUEUE_ACK_BATCH)
    await asyncio.gather(*(release_part(messages[start : start + MAX_QUEUE_ACK_BATCH]) for start in starts))


async def _receive_with_stop(
    queue: AsyncQueueHandle,
    room: int,
    wait_ms: int,
    visibility_seconds: int | None,
    stop_event: asyncio.Event | None,
    linger: Callable[[], bool],
) -> list[AsyncQueueMessage] | None:
    if stop_event is None or wait_ms == 0:
        if stop_event is not None and stop_event.is_set():
            return None
        return await queue.receive(limit=room, wait_ms=wait_ms, visibility_seconds=visibility_seconds)
    if stop_event.is_set():
        return None
    recv_task = asyncio.create_task(queue.receive(limit=room, wait_ms=wait_ms, visibility_seconds=visibility_seconds))
    stop_task = asyncio.create_task(stop_event.wait())
    try:
        done, pending = await asyncio.wait({recv_task, stop_task}, return_when=asyncio.FIRST_COMPLETED)
        if recv_task not in done and linger():
            await asyncio.wait({recv_task}, timeout=_STOP_GRACE_SECONDS)
            if recv_task.done():
                return recv_task.result()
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
    prefetch: int | None = None,
    max_ack_batch: int | None = None,
    retry_delay_ms: int | RetryDelayFn | None = None,
    stop_event: asyncio.Event | None = None,
    on_error: Callable[[TerraScaleError], None] | None = None,
    on_handler_error: Callable[[Exception, AsyncQueueMessage], None] | None = None,
) -> QueueConsumeSummary:
    _validate_consume_options(concurrency, wait_ms, visibility_seconds, max_messages, prefetch, max_ack_batch)
    limit_total = max_messages if max_messages is not None else -1
    fixed = prefetch is not None or limit_total == 1
    base = concurrency + (prefetch or 0) if fixed else concurrency + min(concurrency, MAX_QUEUE_RECEIVE)
    ceiling = base if fixed else max(base, _MAX_CONSUME_AHEAD)
    eff_ack_batch = MAX_QUEUE_ACK_BATCH if max_ack_batch is None else max_ack_batch
    counters = _Counters()
    extender = _AsyncLeaseExtender(queue, visibility_seconds, counters, on_error) if auto_extend else None
    acker = _AsyncBatchAcker(queue, counters, on_error, eff_ack_batch)

    jobs: deque[tuple[AsyncQueueMessage, _LeaseEntry | None]] = deque()
    running: set[asyncio.Task[None]] = set()
    in_handlers = 0
    wake_main = asyncio.Event()
    wake_extra = asyncio.Event()
    held = 0
    reserved = 0
    backlog = False
    handler_ns = 0
    backoff = _MIN_BACKOFF_SECONDS
    failure: TerraScaleError | None = None
    recv_stopping = False
    cancelled = False
    unstarted: list[AsyncQueueMessage] = []

    def wake_receivers() -> None:
        wake_main.set()
        if backlog or recv_stopping or (limit_total >= 0 and counters.received >= limit_total):
            wake_extra.set()

    def reserve_slots() -> int:
        nonlocal held, reserved
        cap = _capacity_for(handler_ns, concurrency, base, ceiling)
        raw_take = min(MAX_QUEUE_RECEIVE, cap - held)
        if raw_take <= 0 or (held > 0 and raw_take < min(MAX_QUEUE_RECEIVE, math.ceil(cap / 2))):
            return 0
        if limit_total >= 0:
            rem = limit_total - counters.received - reserved
            if rem <= 0:
                return 0
            take = min(raw_take, rem)
        else:
            take = raw_take
        held += take
        reserved += take
        return take

    async def handle_one(message: AsyncQueueMessage, entry: _LeaseEntry | None) -> None:
        nonlocal held, in_handlers, handler_ns
        started = time.perf_counter_ns()
        decision: QueueDecision = None
        cause: Exception | None = None
        try:
            decision = await handler(message)
        except Exception as exc:
            cause = exc
        finally:
            if entry is not None:
                entry.done = True
            spent = time.perf_counter_ns() - started
            handler_ns = _observe_ns(handler_ns, spent)
        try:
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
            acker.enqueue(message.id, message.lease)
        finally:
            held -= 1
            in_handlers -= 1
            dispatch()
            wake_receivers()

    dispatching = False
    loop = asyncio.get_running_loop()

    def dispatch() -> None:
        nonlocal held, in_handlers, dispatching
        if dispatching:
            return
        dispatching = True
        started = 0
        try:
            while not cancelled and (stop_event is None or not stop_event.is_set()) and failure is None and in_handlers < concurrency and jobs:
                if started >= _MAX_STARTS_PER_TURN:
                    loop.call_soon(dispatch)
                    return
                msg, entry = jobs.popleft()
                if entry is not None and entry.lost:
                    held -= 1
                    continue
                in_handlers += 1
                started += 1
                task = _start(loop, handle_one(msg, entry))
                if not task.done():
                    running.add(task)
                    task.add_done_callback(running.discard)
        finally:
            dispatching = False

    async def receiver_loop(extra: bool) -> None:
        nonlocal backlog, backoff, failure, recv_stopping, held, reserved
        ev = wake_extra if extra else wake_main
        req_wait = 0 if extra else wait_ms
        while not recv_stopping and (stop_event is None or not stop_event.is_set()):
            if limit_total >= 0 and counters.received >= limit_total:
                wake_receivers()
                return
            if extra and not backlog:
                ev.clear()
                await ev.wait()
                continue
            room = reserve_slots()
            if room <= 0:
                if limit_total >= 0 and counters.received + reserved >= limit_total and reserved == 0:
                    wake_receivers()
                    return
                ev.clear()
                await ev.wait()
                continue
            try:
                messages = await _receive_with_stop(queue, room, req_wait, visibility_seconds, stop_event, lambda: backlog)
            except TerraScaleError as exc:
                held -= room
                reserved -= room
                if stop_event is not None and stop_event.is_set():
                    recv_stopping = True
                    wake_receivers()
                    return
                if not _is_transient_receive_error(exc):
                    if failure is None:
                        failure = exc
                    recv_stopping = True
                    wake_receivers()
                    return
                _report(on_error, exc)
                pause_for = max(backoff, exc.retry_after_seconds or 0.0)
                backoff = min(_MAX_BACKOFF_SECONDS, backoff * 2.0)
                wake_receivers()
                if stop_event is not None:
                    try:
                        await asyncio.wait_for(stop_event.wait(), timeout=pause_for)
                        return
                    except asyncio.TimeoutError:
                        continue
                await asyncio.sleep(pause_for)
                continue
            if messages is None:
                held -= room
                reserved -= room
                recv_stopping = True
                wake_receivers()
                return
            backoff = _MIN_BACKOFF_SECONDS
            got = len(messages)
            reserved -= room
            held -= room - got
            backlog = got == room
            if (stop_event is not None and stop_event.is_set()) or failure is not None:
                held -= got
                unstarted.extend(messages)
                wake_receivers()
                return
            for msg in messages:
                counters.received += 1
                entry = extender.register(msg) if extender is not None else None
                jobs.append((msg, entry))
            dispatch()
            wake_receivers()
        recv_stopping = True
        wake_receivers()

    recv_tasks = [asyncio.create_task(receiver_loop(i > 0)) for i in range(_MAX_CONSUME_RECEIVERS)]
    try:
        await asyncio.gather(*recv_tasks)
        if not cancelled and (stop_event is None or not stop_event.is_set()) and failure is None:
            while jobs or running:
                dispatch()
                if running:
                    await asyncio.wait(running, return_when=asyncio.FIRST_COMPLETED)
    except asyncio.CancelledError:
        cancelled = True
        recv_stopping = True
        for t in recv_tasks:
            t.cancel()
        await asyncio.gather(*recv_tasks, return_exceptions=True)
        for task in list(running):
            task.cancel()
        if running:
            await asyncio.gather(*running, return_exceptions=True)
        raise
    finally:
        recv_stopping = True
        wake_extra.set()
        wake_main.set()
        if jobs:
            while jobs:
                msg, entry = jobs.popleft()
                if entry is not None:
                    entry.done = True
                unstarted.append(msg)
        if not cancelled and running:
            await asyncio.gather(*running, return_exceptions=True)
        if extender is not None:
            await extender.close()
        if cancelled:
            await acker.flush_remaining_quietly()
        else:
            await acker.flush_and_close()
        await _hand_back(queue, unstarted)
    if failure is not None:
        raise failure
    return counters.snapshot()
