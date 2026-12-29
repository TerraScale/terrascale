from __future__ import annotations

import threading
import time
from collections import deque
from queue import Empty, SimpleQueue
from collections.abc import Awaitable, Callable
from dataclasses import dataclass
from typing import TYPE_CHECKING, Any, Literal

from .errors import TerraScaleError
from .queue_models import (
    CODE_LEASE_LOST,
    DEFAULT_CONSUME_WAIT_MS,
    MAX_QUEUE_ACK_BATCH,
    MAX_QUEUE_RECEIVE,
    MAX_QUEUE_WAIT_MS,
    MAX_VISIBILITY_SECONDS,
    QueueConsumeSummary,
    check_int_range,
    parse_iso_timestamp,
    truncate_error_text,
)

if TYPE_CHECKING:
    from .queue import AsyncQueueHandle, AsyncQueueMessage, QueueHandle, QueueMessage

QueueDecision = Literal["ack", "retry"] | dict[str, int] | None
QueueHandler = Callable[["QueueMessage"], QueueDecision]
AsyncQueueHandler = Callable[["AsyncQueueMessage"], Awaitable[QueueDecision]]
RetryDelayFn = Callable[[Any, Exception], int]

_MIN_BACKOFF_SECONDS = 0.25
_MAX_BACKOFF_SECONDS = 30.0
_MAX_RETRY_DELAY_MS = 300_000
_EXTEND_RETRY_SECONDS = 2.0
_MIN_EXTEND_INTERVAL_SECONDS = 0.5
_DEFAULT_EXTEND_INTERVAL_SECONDS = 5.0


def _default_retry_delay_ms(attempt: int) -> int:
    return min(_MAX_RETRY_DELAY_MS, 1000 * (1 << max(0, min(attempt - 1, 16))))


def _retry_delay_for(
    configured: int | RetryDelayFn | None,
    message: Any,
    cause: Exception,
) -> int:
    if configured is None:
        return _default_retry_delay_ms(message.attempt)
    if isinstance(configured, int):
        return max(0, configured)
    value = configured(message, cause)
    return int(value) if value > 0 else 0


def _parse_decision(decision: QueueDecision) -> tuple[bool, int]:
    if decision == "retry":
        return True, 0
    if isinstance(decision, dict) and "retry_delay_ms" in decision:
        raw = decision["retry_delay_ms"]
        return True, max(0, int(raw))
    if isinstance(decision, dict) and "retryDelayMs" in decision:
        raw = decision["retryDelayMs"]
        return True, max(0, int(raw))
    return False, 0


def _extend_delay_seconds(expires_at: str | None) -> float:
    ts = parse_iso_timestamp(expires_at)
    if ts is None:
        return _DEFAULT_EXTEND_INTERVAL_SECONDS
    remaining = ts - time.time()
    return max(_MIN_EXTEND_INTERVAL_SECONDS, remaining / 2.0)


def _validate_consume_options(
    concurrency: int,
    wait_ms: int,
    visibility_seconds: int | None,
    max_messages: int | None,
) -> None:
    check_int_range("concurrency", concurrency, 1, MAX_QUEUE_RECEIVE)
    check_int_range("wait_ms", wait_ms, 0, MAX_QUEUE_WAIT_MS)
    check_int_range("visibility_seconds", visibility_seconds, 1, MAX_VISIBILITY_SECONDS)
    if max_messages is not None:
        if isinstance(max_messages, bool) or not isinstance(max_messages, int) or max_messages < 1:
            raise TerraScaleError("invalid", "validation_error", "max_messages must be an integer >= 1.")


def _report(on_error: Callable[[TerraScaleError], None] | None, error: TerraScaleError) -> None:
    if on_error is not None:
        on_error(error)


@dataclass
class _Counters:
    received: int = 0
    acknowledged: int = 0
    retried: int = 0
    failed: int = 0
    lease_lost: int = 0

    def snapshot(self) -> QueueConsumeSummary:
        return QueueConsumeSummary(
            received=self.received,
            acknowledged=self.acknowledged,
            retried=self.retried,
            failed=self.failed,
            lease_lost=self.lease_lost,
        )


@dataclass(slots=True)
class _LeaseEntry:
    msg_id: str
    lease: str
    expires_at: str
    next_extend_at: float = 0.0
    done: bool = False
    lost: bool = False


class _SyncLeaseExtender:
    def __init__(
        self,
        queue: QueueHandle,
        visibility_seconds: int | None,
        counters: _Counters,
        lock: threading.Lock,
        on_error: Callable[[TerraScaleError], None] | None,
    ) -> None:
        self._queue = queue
        self._visibility_seconds = visibility_seconds
        self._counters = counters
        self._counters_lock = lock
        self._on_error = on_error
        self._entries: dict[int, _LeaseEntry] = {}
        self._inbox: SimpleQueue[_LeaseEntry] = SimpleQueue()
        self._stop = threading.Event()
        self._seq = 0
        self._fallback_delay = max(_MIN_EXTEND_INTERVAL_SECONDS, (visibility_seconds or 30) / 2.0)
        self._thread = threading.Thread(target=self._loop, daemon=True)
        self._thread.start()

    def register(self, message: QueueMessage) -> _LeaseEntry:
        entry = _LeaseEntry(message.id, message.lease, message.expires_at)
        self._inbox.put(entry)
        return entry

    def finish(self, entry: _LeaseEntry) -> None:
        entry.done = True

    def close(self) -> None:
        self._stop.set()
        self._thread.join()

    def _loop(self) -> None:
        sweep_interval = min(0.25, self._fallback_delay / 2.0)
        while not self._stop.wait(sweep_interval):
            while True:
                try:
                    entry = self._inbox.get_nowait()
                except Empty:
                    break
                if not entry.done and not entry.lost:
                    self._seq += 1
                    self._entries[self._seq] = entry
            if not self._entries:
                continue
            now = time.monotonic()
            due: list[_LeaseEntry] = []
            done_keys: list[int] = []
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
                    res = self._queue.extend(
                        entry.msg_id,
                        entry.lease,
                        visibility_seconds=self._visibility_seconds,
                    )
                except TerraScaleError as exc:
                    if exc.code == CODE_LEASE_LOST:
                        entry.lost = True
                        with self._counters_lock:
                            self._counters.lease_lost += 1
                        continue
                    _report(self._on_error, exc)
                    entry.next_extend_at = time.monotonic() + _EXTEND_RETRY_SECONDS
                else:
                    if entry.done:
                        continue
                    entry.expires_at = res.expires_at or ""
                    entry.next_extend_at = time.monotonic() + _extend_delay_seconds(res.expires_at)


class _SyncBatchAcker:
    def __init__(
        self,
        queue: QueueHandle,
        counters: _Counters,
        lock: threading.Lock,
        on_error: Callable[[TerraScaleError], None] | None,
    ) -> None:
        self._queue = queue
        self._counters = counters
        self._counters_lock = lock
        self._on_error = on_error
        self._cond = threading.Condition()
        self._pending: deque[tuple[str, str]] = deque()
        self._stopping = False
        self._thread = threading.Thread(target=self._loop, daemon=True)
        self._thread.start()

    def enqueue(self, msg_id: str, lease: str) -> None:
        with self._cond:
            self._pending.append((msg_id, lease))
            self._cond.notify()

    def flush_and_close(self) -> None:
        with self._cond:
            self._stopping = True
            self._cond.notify_all()
        self._thread.join()

    def _loop(self) -> None:
        while True:
            batch: list[tuple[str, str]] = []
            with self._cond:
                while not self._pending and not self._stopping:
                    self._cond.wait()
                if not self._pending and self._stopping:
                    return
                limit = min(len(self._pending), MAX_QUEUE_ACK_BATCH)
                for _ in range(limit):
                    batch.append(self._pending.popleft())
            try:
                result = self._queue._ack_batch_pairs(batch)
            except TerraScaleError as exc:
                if exc.code == CODE_LEASE_LOST:
                    with self._counters_lock:
                        self._counters.lease_lost += len(batch)
                else:
                    _report(self._on_error, exc)
                continue
            with self._counters_lock:
                self._counters.acknowledged += result.acknowledged
                self._counters.lease_lost += len(result.lost)


def _retry_sync(
    queue: QueueHandle,
    message: QueueMessage,
    delay_ms: int,
    error_text: str | None,
    counters: _Counters,
    lock: threading.Lock,
    on_error: Callable[[TerraScaleError], None] | None,
) -> None:
    try:
        queue.retry(message.id, message.lease, delay_ms=delay_ms if delay_ms > 0 else None, error=error_text)
    except TerraScaleError as exc:
        if exc.code == CODE_LEASE_LOST:
            with lock:
                counters.lease_lost += 1
        else:
            _report(on_error, exc)
    else:
        with lock:
            counters.retried += 1


def _handle_sync(
    queue: QueueHandle,
    handler: QueueHandler,
    message: QueueMessage,
    counters: _Counters,
    lock: threading.Lock,
    acker: _SyncBatchAcker | None,
    extender: _SyncLeaseExtender | None,
    retry_delay_ms: int | RetryDelayFn | None,
    on_error: Callable[[TerraScaleError], None] | None,
    on_handler_error: Callable[[Exception, QueueMessage], None] | None,
) -> None:
    entry = extender.register(message) if extender is not None else None
    decision: QueueDecision = None
    cause: Exception | None = None
    try:
        decision = handler(message)
    except Exception as exc:
        cause = exc
    finally:
        if entry is not None:
            entry.done = True
    if entry is not None and entry.lost:
        if cause is not None:
            with lock:
                counters.failed += 1
            if on_handler_error is not None:
                on_handler_error(cause, message)
        return
    if cause is not None:
        with lock:
            counters.failed += 1
        if on_handler_error is not None:
            on_handler_error(cause, message)
        delay = _retry_delay_for(retry_delay_ms, message, cause)
        _retry_sync(queue, message, delay, truncate_error_text(str(cause)), counters, lock, on_error)
        return
    should_retry, delay = _parse_decision(decision)
    if should_retry:
        _retry_sync(queue, message, delay, None, counters, lock, on_error)
        return
    if acker is not None:
        acker.enqueue(message.id, message.lease)
    else:
        try:
            result = queue._ack_batch_pairs([(message.id, message.lease)])
        except TerraScaleError as exc:
            if exc.code == CODE_LEASE_LOST:
                with lock:
                    counters.lease_lost += 1
            else:
                _report(on_error, exc)
        else:
            with lock:
                counters.acknowledged += result.acknowledged
                counters.lease_lost += len(result.lost)


def consume_queue(
    queue: QueueHandle,
    handler: QueueHandler,
    *,
    concurrency: int = 1,
    wait_ms: int = DEFAULT_CONSUME_WAIT_MS,
    visibility_seconds: int | None = None,
    auto_extend: bool = True,
    max_messages: int | None = None,
    retry_delay_ms: int | RetryDelayFn | None = None,
    stop_event: threading.Event | None = None,
    on_error: Callable[[TerraScaleError], None] | None = None,
    on_handler_error: Callable[[Exception, QueueMessage], None] | None = None,
) -> QueueConsumeSummary:
    _validate_consume_options(concurrency, wait_ms, visibility_seconds, max_messages)
    counters = _Counters()
    counters_lock = threading.Lock()
    extender = _SyncLeaseExtender(queue, visibility_seconds, counters, counters_lock, on_error) if auto_extend else None
    acker = _SyncBatchAcker(queue, counters, counters_lock, on_error) if concurrency > 1 else None
    work_lock = threading.Lock()
    work_cond = threading.Condition(work_lock)
    pump_cond = threading.Condition(work_lock)
    work_pending: deque[QueueMessage] = deque()
    work_stopping = False
    active = 0
    notify_at = max(0, concurrency // 2)
    backoff = _MIN_BACKOFF_SECONDS
    limit_total = max_messages if max_messages is not None else -1
    failure: TerraScaleError | None = None

    def worker_loop() -> None:
        nonlocal active
        while True:
            with work_lock:
                while not work_pending and not work_stopping:
                    work_cond.wait()
                if not work_pending and work_stopping:
                    return
                msg = work_pending.popleft()
                active += 1
            try:
                _handle_sync(
                    queue,
                    handler,
                    msg,
                    counters,
                    counters_lock,
                    acker,
                    extender,
                    retry_delay_ms,
                    on_error,
                    on_handler_error,
                )
            finally:
                with work_lock:
                    active -= 1
                    busy = active + len(work_pending)
                    if busy == 0 or busy == notify_at:
                        pump_cond.notify()

    workers: list[threading.Thread] = []
    if concurrency > 1:
        for _ in range(concurrency):
            worker = threading.Thread(target=worker_loop, daemon=True)
            worker.start()
            workers.append(worker)
    try:
        while stop_event is None or not stop_event.is_set():
            if limit_total >= 0 and counters.received >= limit_total:
                break
            if workers:
                with work_lock:
                    while active + len(work_pending) >= concurrency:
                        if stop_event is not None and stop_event.is_set():
                            break
                        pump_cond.wait(timeout=0.5)
                    if stop_event is not None and stop_event.is_set():
                        break
                    busy = active + len(work_pending)
                    if busy > notify_at:
                        pump_cond.wait(timeout=0.001)
                        if stop_event is not None and stop_event.is_set():
                            break
                    room = concurrency - active - len(work_pending)
            else:
                room = 1
            if limit_total >= 0:
                room = min(room, limit_total - counters.received)
            room = min(room, MAX_QUEUE_RECEIVE)
            try:
                messages = queue.receive(limit=room, wait_ms=wait_ms, visibility_seconds=visibility_seconds)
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
                    if stop_event.wait(pause_for):
                        break
                else:
                    time.sleep(pause_for)
                continue
            backoff = _MIN_BACKOFF_SECONDS
            if not messages:
                continue
            if workers:
                counters.received += len(messages)
                with work_lock:
                    work_pending.extend(messages)
                    work_cond.notify(len(messages))
            else:
                for msg in messages:
                    counters.received += 1
                    _handle_sync(
                        queue,
                        handler,
                        msg,
                        counters,
                        counters_lock,
                        None,
                        extender,
                        retry_delay_ms,
                        on_error,
                        on_handler_error,
                    )
    finally:
        if workers:
            with work_lock:
                work_stopping = True
                work_cond.notify_all()
            for worker in workers:
                worker.join()
        if extender is not None:
            extender.close()
        if acker is not None:
            acker.flush_and_close()
    if failure is not None:
        raise failure
    return counters.snapshot()
