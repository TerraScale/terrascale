from __future__ import annotations

import math
import threading
import time
from collections import deque
from collections.abc import Callable
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass
from queue import Empty, SimpleQueue
from typing import TYPE_CHECKING, Any, Literal

from .errors import NON_RETRYABLE_CODES, TerraScaleError
from .queue_models import (
    CODE_LEASE_LOST,
    DEFAULT_CONSUME_WAIT_MS,
    MAX_QUEUE_ACK_BATCH,
    MAX_QUEUE_BATCH,
    MAX_QUEUE_RECEIVE,
    MAX_QUEUE_WAIT_MS,
    MAX_VISIBILITY_SECONDS,
    QueueConsumeSummary,
    check_int_range,
    parse_iso_timestamp,
    truncate_error_text,
)

if TYPE_CHECKING:
    from .queue import AsyncQueueMessage, QueueHandle, QueueMessage

QueueDecision = Literal["ack", "retry"] | dict[str, int] | None
QueueHandler = Callable[["QueueMessage"], QueueDecision]
AsyncQueueHandler = Callable[["AsyncQueueMessage"], Any]
RetryDelayFn = Callable[[Any, Exception], int]

_MIN_BACKOFF_SECONDS = 0.25
_MAX_BACKOFF_SECONDS = 30.0
_MAX_RETRY_DELAY_MS = 300_000
_EXTEND_RETRY_SECONDS = 2.0
_MIN_EXTEND_INTERVAL_SECONDS = 0.1
_DEFAULT_EXTEND_INTERVAL_SECONDS = 5.0
_MAX_CONSUME_ACK_IN_FLIGHT = 10
_MAX_CONSUME_RECEIVERS = 12
_MAX_CONSUME_RENEWALS = 16
_MAX_CONSUME_AHEAD = 4_000
_CONSUME_AHEAD_TIME_NS = 500_000_000
_CONSUME_ACK_BATCH = 100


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
    prefetch: int | None = None,
    max_ack_batch: int | None = None,
) -> None:
    check_int_range("concurrency", concurrency, 1, MAX_QUEUE_BATCH)
    check_int_range("wait_ms", wait_ms, 0, MAX_QUEUE_WAIT_MS)
    check_int_range("visibility_seconds", visibility_seconds, 1, MAX_VISIBILITY_SECONDS)
    check_int_range("prefetch", prefetch, 0, MAX_QUEUE_RECEIVE)
    check_int_range("max_ack_batch", max_ack_batch, 1, MAX_QUEUE_ACK_BATCH)
    if max_messages is not None and (isinstance(max_messages, bool) or not isinstance(max_messages, int) or max_messages < 1):
        raise TerraScaleError("invalid", "validation_error", "max_messages must be an integer >= 1.")


def _is_transient_receive_error(exc: TerraScaleError) -> bool:
    if exc.retryable:
        return True
    if exc.code in NON_RETRYABLE_CODES:
        return False
    return exc.kind in ("network", "timeout") or (
        exc.kind == "http" and exc.status in (429, 502, 503, 504)
    )


def _report(on_error: Callable[[TerraScaleError], None] | None, error: TerraScaleError) -> None:
    if on_error is not None:
        on_error(error)


def _observe_ns(last_ns: int, spent_ns: int) -> int:
    nxt = max(spent_ns, 1)
    if last_ns > 0 and nxt < last_ns:
        return max(last_ns - (last_ns - nxt) // 8, 1)
    if last_ns > 0:
        return last_ns + (nxt - last_ns + 1) // 2
    return nxt


def _capacity_for(handler_ns: int, concurrency: int, base: int, ceiling: int) -> int:
    if handler_ns <= 0 or ceiling == base:
        return base
    ahead = (concurrency * _CONSUME_AHEAD_TIME_NS) // handler_ns
    return min(max(ahead, base), ceiling)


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
        self._pool = ThreadPoolExecutor(max_workers=_MAX_CONSUME_RENEWALS)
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
        self._pool.shutdown()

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
            if len(due) == 1:
                self._renew(due[0])
            elif due:
                list(self._pool.map(self._renew, due))

    def _renew(self, entry: _LeaseEntry) -> None:
        if entry.done or entry.lost:
            return
        try:
            res = self._queue.extend(
                entry.msg_id,
                entry.lease,
                visibility_seconds=self._visibility_seconds,
            )
        except TerraScaleError as exc:
            if entry.done:
                return
            if exc.code == CODE_LEASE_LOST:
                entry.lost = True
                with self._counters_lock:
                    self._counters.lease_lost += 1
                return
            _report(self._on_error, exc)
            entry.next_extend_at = time.monotonic() + _EXTEND_RETRY_SECONDS
        else:
            if entry.done:
                return
            entry.expires_at = res.expires_at or ""
            entry.next_extend_at = time.monotonic() + _extend_delay_seconds(res.expires_at)


class _SyncBatchAcker:
    def __init__(
        self,
        queue: QueueHandle,
        counters: _Counters,
        lock: threading.Lock,
        on_error: Callable[[TerraScaleError], None] | None,
        max_batch: int = MAX_QUEUE_ACK_BATCH,
    ) -> None:
        self._queue = queue
        self._counters = counters
        self._counters_lock = lock
        self._on_error = on_error
        self._max_batch = max_batch
        self._threshold = min(_CONSUME_ACK_BATCH, max_batch)
        self._cond = threading.Condition()
        self._pending: deque[tuple[str, str]] = deque()
        self._in_flight = 0
        self._stopping = False
        self._threads = [threading.Thread(target=self._loop, daemon=True) for _ in range(_MAX_CONSUME_ACK_IN_FLIGHT)]
        for thread in self._threads:
            thread.start()

    def enqueue(self, msg_id: str, lease: str) -> None:
        with self._cond:
            self._pending.append((msg_id, lease))
            if (len(self._pending) == 1 and self._in_flight == 0) or (
                self._in_flight < _MAX_CONSUME_ACK_IN_FLIGHT and len(self._pending) % self._threshold == 0
            ):
                self._cond.notify()

    def flush_and_close(self) -> None:
        with self._cond:
            self._stopping = True
            self._cond.notify_all()
        for thread in self._threads:
            thread.join()

    def _loop(self) -> None:
        while True:
            batch: list[tuple[str, str]] = []
            with self._cond:
                while True:
                    if not self._pending:
                        if self._stopping:
                            return
                        self._cond.wait()
                        continue
                    if self._in_flight > 0 and not self._stopping and len(self._pending) < self._threshold:
                        self._cond.wait()
                        continue
                    break
                limit = min(len(self._pending), self._max_batch)
                for _ in range(limit):
                    batch.append(self._pending.popleft())
                self._in_flight += 1
            try:
                result = self._queue._ack_batch_pairs(batch)
            except TerraScaleError as exc:
                if exc.code == CODE_LEASE_LOST:
                    with self._counters_lock:
                        self._counters.lease_lost += len(batch)
                else:
                    _report(self._on_error, exc)
            else:
                with self._counters_lock:
                    self._counters.acknowledged += result.acknowledged
                    self._counters.lease_lost += len(result.lost)
            finally:
                with self._cond:
                    self._in_flight -= 1
                    if self._pending and (self._in_flight == 0 or self._stopping or len(self._pending) >= self._threshold):
                        self._cond.notify()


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


def _handle_sync_with_entry(
    queue: QueueHandle,
    handler: QueueHandler,
    message: QueueMessage,
    entry: _LeaseEntry | None,
    counters: _Counters,
    lock: threading.Lock,
    acker: _SyncBatchAcker | None,
    retry_delay_ms: int | RetryDelayFn | None,
    on_error: Callable[[TerraScaleError], None] | None,
    on_handler_error: Callable[[Exception, QueueMessage], None] | None,
) -> int:
    started = time.perf_counter_ns()
    decision: QueueDecision = None
    cause: Exception | None = None
    try:
        decision = handler(message)
    except Exception as exc:
        cause = exc
    finally:
        if entry is not None:
            entry.done = True
    spent = time.perf_counter_ns() - started
    if entry is not None and entry.lost:
        if cause is not None:
            with lock:
                counters.failed += 1
            if on_handler_error is not None:
                on_handler_error(cause, message)
        return spent
    if cause is not None:
        with lock:
            counters.failed += 1
        if on_handler_error is not None:
            on_handler_error(cause, message)
        delay = _retry_delay_for(retry_delay_ms, message, cause)
        _retry_sync(queue, message, delay, truncate_error_text(str(cause)), counters, lock, on_error)
        return spent
    should_retry, delay = _parse_decision(decision)
    if should_retry:
        _retry_sync(queue, message, delay, None, counters, lock, on_error)
        return spent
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
    return spent


def _hand_back(queue: QueueHandle, messages: list[QueueMessage]) -> None:
    def retry_one(message: QueueMessage) -> None:
        try:
            queue.retry(message.id, message.lease, delay_ms=0)
        except TerraScaleError:
            pass

    def release_part(part: list[QueueMessage]) -> None:
        try:
            queue.release(part)
        except TerraScaleError as exc:
            if exc.status in (404, 405):
                list(fallback.map(retry_one, part))

    if not messages:
        return
    with ThreadPoolExecutor(max_workers=16) as fallback:
        if len(messages) <= MAX_QUEUE_ACK_BATCH:
            release_part(messages)
        else:
            chunks = (messages[i : i + MAX_QUEUE_ACK_BATCH] for i in range(0, len(messages), MAX_QUEUE_ACK_BATCH))
            with ThreadPoolExecutor(max_workers=4) as pool:
                list(pool.map(release_part, chunks))


def consume_queue(
    queue: QueueHandle,
    handler: QueueHandler,
    *,
    concurrency: int = 1,
    wait_ms: int = DEFAULT_CONSUME_WAIT_MS,
    visibility_seconds: int | None = None,
    auto_extend: bool = True,
    max_messages: int | None = None,
    prefetch: int | None = None,
    max_ack_batch: int | None = None,
    retry_delay_ms: int | RetryDelayFn | None = None,
    stop_event: threading.Event | None = None,
    on_error: Callable[[TerraScaleError], None] | None = None,
    on_handler_error: Callable[[Exception, QueueMessage], None] | None = None,
) -> QueueConsumeSummary:
    _validate_consume_options(concurrency, wait_ms, visibility_seconds, max_messages, prefetch, max_ack_batch)
    limit_total = max_messages if max_messages is not None else -1
    fixed = prefetch is not None or limit_total == 1
    base = concurrency + (prefetch or 0) if fixed else concurrency + min(concurrency, MAX_QUEUE_RECEIVE)
    ceiling = base if fixed else max(base, _MAX_CONSUME_AHEAD)
    eff_ack_batch = MAX_QUEUE_ACK_BATCH if max_ack_batch is None else max_ack_batch
    counters = _Counters()
    counters_lock = threading.Lock()
    extender = _SyncLeaseExtender(queue, visibility_seconds, counters, counters_lock, on_error) if auto_extend else None
    acker = _SyncBatchAcker(queue, counters, counters_lock, on_error, eff_ack_batch)

    state_lock = threading.Lock()
    work_cond = threading.Condition(state_lock)
    main_cond = threading.Condition(state_lock)
    extra_cond = threading.Condition(state_lock)
    work_pending: deque[tuple[QueueMessage, _LeaseEntry | None]] = deque()
    work_stopping = False
    recv_stopping = False
    held = 0
    backlog = False
    handler_ns = 0
    backoff = _MIN_BACKOFF_SECONDS
    failure: TerraScaleError | None = None
    unstarted: list[QueueMessage] = []

    def wake_receivers_locked() -> None:
        main_cond.notify()
        if recv_stopping or (limit_total >= 0 and counters.received >= limit_total):
            extra_cond.notify_all()
        elif backlog:
            extra_cond.notify()

    def reserve_slots() -> int:
        nonlocal held
        cap = _capacity_for(handler_ns, concurrency, base, ceiling)
        raw_take = min(MAX_QUEUE_RECEIVE, cap - held)
        if raw_take <= 0 or (held > 0 and raw_take < min(MAX_QUEUE_RECEIVE, math.ceil(cap / 2))):
            return 0
        if limit_total >= 0:
            rem = limit_total - counters.received - (held - len(work_pending) - active_count[0])
            if rem <= 0:
                return 0
            take = min(raw_take, rem)
        else:
            take = raw_take
        held += take
        return take

    active_count = [0]

    def release_slots(n: int) -> None:
        nonlocal held
        if n <= 0:
            return
        with state_lock:
            held -= n
            wake_receivers_locked()

    def worker_loop() -> None:
        nonlocal held, handler_ns
        while True:
            with state_lock:
                while not work_pending and not work_stopping:
                    work_cond.wait()
                if not work_pending and work_stopping:
                    return
                if failure is not None or (stop_event is not None and stop_event.is_set()):
                    while work_pending:
                        dropped_msg, dropped_entry = work_pending.popleft()
                        if dropped_entry is not None:
                            dropped_entry.done = True
                        unstarted.append(dropped_msg)
                        held -= 1
                    wake_receivers_locked()
                    return
                msg, entry = work_pending.popleft()
                active_count[0] += 1
            spent = 1
            try:
                if entry is not None and entry.lost:
                    continue
                spent = _handle_sync_with_entry(
                    queue,
                    handler,
                    msg,
                    entry,
                    counters,
                    counters_lock,
                    acker,
                    retry_delay_ms,
                    on_error,
                    on_handler_error,
                )
            finally:
                with state_lock:
                    active_count[0] -= 1
                    held -= 1
                    handler_ns = _observe_ns(handler_ns, spent)
                    if not work_pending or held % 32 == 0 or held <= 2 * MAX_QUEUE_RECEIVE:
                        wake_receivers_locked()

    def receiver_loop(extra: bool) -> None:
        nonlocal backlog, backoff, failure, recv_stopping, held
        cond = extra_cond if extra else main_cond
        req_wait = 0 if extra else wait_ms
        if stop_event is not None:
            req_wait = min(req_wait, 1000)
        while True:
            with state_lock:
                if recv_stopping or (stop_event is not None and stop_event.is_set()):
                    return
                if limit_total >= 0 and counters.received >= limit_total:
                    return
                if extra and not backlog:
                    cond.wait(timeout=0.5)
                    continue
                room = reserve_slots()
                if room <= 0:
                    cond.wait(timeout=0.5)
                    continue
            try:
                messages = queue.receive(limit=room, wait_ms=req_wait, visibility_seconds=visibility_seconds)
            except TerraScaleError as exc:
                release_slots(room)
                if stop_event is not None and stop_event.is_set():
                    with state_lock:
                        recv_stopping = True
                        wake_receivers_locked()
                    return
                if not _is_transient_receive_error(exc):
                    with state_lock:
                        if failure is None:
                            failure = exc
                        recv_stopping = True
                        wake_receivers_locked()
                    return
                _report(on_error, exc)
                pause_for = max(backoff, exc.retry_after_seconds or 0.0)
                backoff = min(_MAX_BACKOFF_SECONDS, backoff * 2.0)
                if stop_event is not None:
                    if stop_event.wait(pause_for):
                        return
                else:
                    time.sleep(pause_for)
                continue
            backoff = _MIN_BACKOFF_SECONDS
            got = len(messages)
            unused = room - got
            with state_lock:
                backlog = got == room
                if unused > 0:
                    held -= unused
                if recv_stopping or (stop_event is not None and stop_event.is_set()):
                    held -= got
                    unstarted.extend(messages)
                    wake_receivers_locked()
                    return
                if got > 0:
                    entries = [(msg, extender.register(msg) if extender is not None else None) for msg in messages]
                    counters.received += got
                    work_pending.extend(entries)
                    work_cond.notify(got)
                wake_receivers_locked()

    workers = [threading.Thread(target=worker_loop, daemon=True) for _ in range(concurrency)]
    for w in workers:
        w.start()
    receivers = [threading.Thread(target=receiver_loop, args=(i > 0,), daemon=True) for i in range(_MAX_CONSUME_RECEIVERS)]
    for r in receivers:
        r.start()
    try:
        for r in receivers:
            r.join()
    finally:
        with state_lock:
            recv_stopping = True
            work_stopping = True
            if (stop_event is not None and stop_event.is_set()) or failure is not None:
                while work_pending:
                    dropped_msg, dropped_entry = work_pending.popleft()
                    if dropped_entry is not None:
                        dropped_entry.done = True
                    unstarted.append(dropped_msg)
                    held -= 1
            work_cond.notify_all()
            wake_receivers_locked()
            ready_to_release, unstarted = unstarted, []
        _hand_back(queue, ready_to_release)
        for w in workers:
            w.join()
        _hand_back(queue, unstarted)
        if extender is not None:
            extender.close()
        acker.flush_and_close()
    if failure is not None:
        raise failure
    return counters.snapshot()
