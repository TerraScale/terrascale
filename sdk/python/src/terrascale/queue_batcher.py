from __future__ import annotations

import threading
import weakref
from collections import deque
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass, field
from typing import Any

from .errors import TerraScaleError
from .queue_models import CODE_LEASE_LOST, MAX_QUEUE_BATCH, QueueMutation, QueueSent
from .transport import AsyncTransport, RequestOptions, SyncTransport

QUEUE_AUTO_BATCH_MAX_IN_FLIGHT = 16
QUEUE_AUTO_BATCH_MAX_BYTES = 1_900_000
FALLBACK_CONCURRENCY = 8


def closed_error() -> TerraScaleError:
    return TerraScaleError("aborted", "aborted", "Client is closed.", retryable=False, outcome_unknown=False)


def lease_lost_error() -> TerraScaleError:
    return TerraScaleError(
        "http",
        CODE_LEASE_LOST,
        "The message lease is no longer active.",
        status=409,
        retryable=False,
        outcome_unknown=False,
    )


def clone_error(error: TerraScaleError) -> TerraScaleError:
    return TerraScaleError(
        error.kind,
        error.code,
        error.message,
        status=error.status,
        request_id=error.request_id,
        retry_after_seconds=error.retry_after_seconds,
        retryable=error.retryable,
        outcome_unknown=error.outcome_unknown,
        region=error.region,
        failover=error.failover,
    )


def is_batch_content_error(error: TerraScaleError) -> bool:
    return error.kind == "http" and error.status in (400, 413)


def auth_key_for(transport: SyncTransport | AsyncTransport) -> str | None:
    state = transport.state
    if state._has_default_auth:
        return state.default_headers.get("authorization")
    return state._bearer_header()


def options_for_auth(transport: SyncTransport | AsyncTransport, auth_key: str | None) -> RequestOptions | None:
    try:
        current = auth_key_for(transport)
    except TerraScaleError:
        current = None
    if auth_key == current:
        return None
    if auth_key is not None:
        return RequestOptions(headers={"authorization": auth_key})
    return None


@dataclass(slots=True)
class _SyncSendItem:
    payload: bytes
    idempotent: bool
    auth_key: str | None
    done: bool = False
    leader_batch: list[_SyncSendItem] | None = None
    result: QueueSent | None = None
    error: BaseException | None = None
    event: threading.Event = field(default_factory=threading.Event)


@dataclass(slots=True)
class _SyncAckItem:
    msg_id: str
    lease: str
    payload: bytes
    auth_key: str | None
    done: bool = False
    leader_batch: list[_SyncAckItem] | None = None
    result: QueueMutation | None = None
    error: BaseException | None = None
    event: threading.Event = field(default_factory=threading.Event)


def _pop_send_batch(pending: deque[_SyncSendItem]) -> list[_SyncSendItem]:
    batch: list[_SyncSendItem] = []
    batch_bytes = 14
    idempotent = False
    auth_key: str | None = None
    while pending and len(batch) < MAX_QUEUE_BATCH:
        nxt = pending[0]
        item_len = len(nxt.payload)
        if batch:
            if nxt.idempotent != idempotent or nxt.auth_key != auth_key:
                break
            if batch_bytes + item_len + 1 > QUEUE_AUTO_BATCH_MAX_BYTES:
                break
        else:
            idempotent = nxt.idempotent
            auth_key = nxt.auth_key
        pending.popleft()
        batch.append(nxt)
        batch_bytes += item_len + (1 if len(batch) > 1 else 0)
    return batch


def _pop_ack_batch(pending: deque[_SyncAckItem]) -> list[_SyncAckItem]:
    batch: list[_SyncAckItem] = []
    batch_bytes = 14
    auth_key: str | None = None
    seen_ids: set[str] | None = None
    while pending and len(batch) < MAX_QUEUE_BATCH:
        nxt = pending[0]
        item_len = len(nxt.payload)
        if batch:
            if nxt.auth_key != auth_key:
                break
            if batch_bytes + item_len + 1 > QUEUE_AUTO_BATCH_MAX_BYTES:
                break
            if len(batch) == 1:
                if batch[0].msg_id == nxt.msg_id:
                    break
                seen_ids = {batch[0].msg_id}
            elif seen_ids is not None and nxt.msg_id in seen_ids:
                break
        else:
            auth_key = nxt.auth_key
        pending.popleft()
        batch.append(nxt)
        if seen_ids is not None:
            seen_ids.add(nxt.msg_id)
        batch_bytes += item_len + (1 if len(batch) > 1 else 0)
    return batch


def _settle_send(item: _SyncSendItem, result: QueueSent | None, error: BaseException | None) -> None:
    item.result = result
    item.error = error
    item.done = True
    item.event.set()


def _settle_ack(item: _SyncAckItem, result: QueueMutation | None, error: BaseException | None) -> None:
    item.result = result
    item.error = error
    item.done = True
    item.event.set()


def _exec_send_batch(
    transport: SyncTransport,
    send_path: str,
    batch_path: str,
    scope: str,
    db_key: str,
    batch: list[_SyncSendItem],
) -> None:
    if len(batch) == 1:
        item = batch[0]
        opts = options_for_auth(transport, item.auth_key)
        try:
            raw = transport.fast_post(send_path, scope, db_key, item.payload, idempotent=item.idempotent, options=opts)
            _settle_send(item, QueueSent.from_dict(raw), None)
        except BaseException as exc:
            _settle_send(item, None, exc)
        return
    body = b'{"messages":[' + b",".join(it.payload for it in batch) + b"]}"
    idempotent = batch[0].idempotent
    opts = options_for_auth(transport, batch[0].auth_key)
    try:
        raw = transport.fast_post(batch_path, scope, db_key, body, idempotent=idempotent, options=opts)
    except TerraScaleError as exc:
        if is_batch_content_error(exc):
            def send_one(it: _SyncSendItem) -> None:
                it_opts = options_for_auth(transport, it.auth_key)
                try:
                    res = transport.fast_post(send_path, scope, db_key, it.payload, idempotent=it.idempotent, options=it_opts)
                    _settle_send(it, QueueSent.from_dict(res), None)
                except BaseException as inner:
                    _settle_send(it, None, inner)

            with ThreadPoolExecutor(max_workers=min(FALLBACK_CONCURRENCY, len(batch))) as pool:
                list(pool.map(send_one, batch))
            return
        for item in batch:
            _settle_send(item, None, clone_error(exc))
        return
    except BaseException as exc:
        err = TerraScaleError("network", "network_error", str(exc), retryable=False, outcome_unknown=not idempotent)
        for item in batch:
            _settle_send(item, None, clone_error(err))
        return
    receipts = raw.get("messages") if isinstance(raw, dict) else None
    if not isinstance(receipts, list) or len(receipts) != len(batch):
        err = TerraScaleError(
            "parse",
            "parse_error",
            "Batch receipt count does not match sent messages.",
            retryable=False,
            outcome_unknown=True,
        )
        for item in batch:
            _settle_send(item, None, clone_error(err))
        return
    for item, receipt in zip(batch, receipts):
        _settle_send(item, QueueSent.from_dict(receipt), None)


def _exec_ack_batch(
    transport: SyncTransport,
    ack_path: str,
    ack_batch_path: str,
    scope: str,
    db_key: str,
    batch: list[_SyncAckItem],
) -> None:
    if len(batch) == 1:
        item = batch[0]
        opts = options_for_auth(transport, item.auth_key)
        try:
            raw = transport.fast_post(ack_path, scope, db_key, item.payload, idempotent=False, options=opts)
            _settle_ack(item, QueueMutation.from_dict(raw), None)
        except BaseException as exc:
            _settle_ack(item, None, exc)
        return
    body = b'{"messages":[' + b",".join(it.payload for it in batch) + b"]}"
    opts = options_for_auth(transport, batch[0].auth_key)
    try:
        raw = transport.fast_post(ack_batch_path, scope, db_key, body, idempotent=False, options=opts)
    except TerraScaleError as exc:
        if is_batch_content_error(exc):
            def ack_one(it: _SyncAckItem) -> None:
                it_opts = options_for_auth(transport, it.auth_key)
                try:
                    res = transport.fast_post(ack_path, scope, db_key, it.payload, idempotent=False, options=it_opts)
                    _settle_ack(it, QueueMutation.from_dict(res), None)
                except BaseException as inner:
                    _settle_ack(it, None, inner)

            with ThreadPoolExecutor(max_workers=min(FALLBACK_CONCURRENCY, len(batch))) as pool:
                list(pool.map(ack_one, batch))
            return
        for item in batch:
            _settle_ack(item, None, clone_error(exc))
        return
    except BaseException as exc:
        err = TerraScaleError("network", "network_error", str(exc), retryable=False, outcome_unknown=True)
        for item in batch:
            _settle_ack(item, None, clone_error(err))
        return
    raw_lost = raw.get("lost") if isinstance(raw, dict) else None
    lost_set = set(str(x) for x in raw_lost) if isinstance(raw_lost, list) and raw_lost else None
    for item in batch:
        if lost_set is not None and item.msg_id in lost_set:
            _settle_ack(item, None, lease_lost_error())
        else:
            _settle_ack(item, QueueMutation(id=item.msg_id), None)


class _SyncQueuePathBatcher:
    def __init__(
        self,
        transport: SyncTransport,
        send_path: str,
        batch_path: str,
        ack_path: str,
        ack_batch_path: str,
        scope: str,
        db_key: str,
        on_idle: Any,
    ) -> None:
        self._transport = transport
        self._send_path = send_path
        self._batch_path = batch_path
        self._ack_path = ack_path
        self._ack_batch_path = ack_batch_path
        self._scope = scope
        self._db_key = db_key
        self._on_idle = on_idle
        self._lock = threading.Lock()
        self._send_pending: deque[_SyncSendItem] = deque()
        self._ack_pending: deque[_SyncAckItem] = deque()
        self._send_in_flight = 0
        self._ack_in_flight = 0
        self._closed = False
        self._idle_event = threading.Event()
        self._idle_event.set()

    def _check_idle_locked(self) -> None:
        if self._send_in_flight == 0 and self._ack_in_flight == 0 and not self._send_pending and not self._ack_pending:
            self._idle_event.set()
            self._on_idle()

    def _drain_send_loop(self, initial: list[_SyncSendItem]) -> None:
        batch = initial
        while True:
            _exec_send_batch(
                self._transport,
                self._send_path,
                self._batch_path,
                self._scope,
                self._db_key,
                batch,
            )
            with self._lock:
                if self._closed or not self._send_pending:
                    self._send_in_flight -= 1
                    while self._send_pending:
                        _settle_send(self._send_pending.popleft(), None, closed_error())
                    self._check_idle_locked()
                    return
                next_batch = _pop_send_batch(self._send_pending)
                if not next_batch:
                    self._send_in_flight -= 1
                    self._check_idle_locked()
                    return
                while self._send_in_flight < QUEUE_AUTO_BATCH_MAX_IN_FLIGHT and self._send_pending:
                    extra = _pop_send_batch(self._send_pending)
                    if not extra:
                        break
                    carrier = extra[0]
                    carrier.leader_batch = extra
                    self._send_in_flight += 1
                    carrier.event.set()
            batch = next_batch

    def _drain_ack_loop(self, initial: list[_SyncAckItem]) -> None:
        batch = initial
        while True:
            _exec_ack_batch(
                self._transport,
                self._ack_path,
                self._ack_batch_path,
                self._scope,
                self._db_key,
                batch,
            )
            with self._lock:
                if self._closed or not self._ack_pending:
                    self._ack_in_flight -= 1
                    while self._ack_pending:
                        _settle_ack(self._ack_pending.popleft(), None, closed_error())
                    self._check_idle_locked()
                    return
                next_batch = _pop_ack_batch(self._ack_pending)
                if not next_batch:
                    self._ack_in_flight -= 1
                    self._check_idle_locked()
                    return
                while self._ack_in_flight < QUEUE_AUTO_BATCH_MAX_IN_FLIGHT and self._ack_pending:
                    extra = _pop_ack_batch(self._ack_pending)
                    if not extra:
                        break
                    carrier = extra[0]
                    carrier.leader_batch = extra
                    self._ack_in_flight += 1
                    carrier.event.set()
            batch = next_batch

    def send(self, payload: bytes, idempotent: bool) -> QueueSent:
        auth_key = auth_key_for(self._transport)
        item = _SyncSendItem(payload=payload, idempotent=idempotent, auth_key=auth_key)
        initial: list[_SyncSendItem] | None = None
        with self._lock:
            if self._closed:
                raise closed_error()
            if self._send_in_flight == 0 and not self._send_pending:
                self._send_in_flight = 1
                self._idle_event.clear()
                initial = [item]
            else:
                self._send_pending.append(item)
                self._idle_event.clear()
                if self._send_in_flight < QUEUE_AUTO_BATCH_MAX_IN_FLIGHT and len(self._send_pending) >= MAX_QUEUE_BATCH:
                    self._send_in_flight += 1
                    initial = _pop_send_batch(self._send_pending)
        if initial is not None:
            self._drain_send_loop(initial)
        while not item.done:
            item.event.wait()
            if item.leader_batch is not None:
                promoted = item.leader_batch
                item.leader_batch = None
                self._drain_send_loop(promoted)
        if item.error is not None:
            raise item.error
        assert item.result is not None
        return item.result

    def ack(self, msg_id: str, lease: str, payload: bytes) -> QueueMutation:
        auth_key = auth_key_for(self._transport)
        item = _SyncAckItem(msg_id=msg_id, lease=lease, payload=payload, auth_key=auth_key)
        initial: list[_SyncAckItem] | None = None
        with self._lock:
            if self._closed:
                raise closed_error()
            if self._ack_in_flight == 0 and not self._ack_pending:
                self._ack_in_flight = 1
                self._idle_event.clear()
                initial = [item]
            else:
                self._ack_pending.append(item)
                self._idle_event.clear()
                if self._ack_in_flight < QUEUE_AUTO_BATCH_MAX_IN_FLIGHT and len(self._ack_pending) >= MAX_QUEUE_BATCH:
                    self._ack_in_flight += 1
                    initial = _pop_ack_batch(self._ack_pending)
        if initial is not None:
            self._drain_ack_loop(initial)
        while not item.done:
            item.event.wait()
            if item.leader_batch is not None:
                promoted = item.leader_batch
                item.leader_batch = None
                self._drain_ack_loop(promoted)
        if item.error is not None:
            raise item.error
        assert item.result is not None
        return item.result

    def close(self) -> None:
        with self._lock:
            self._closed = True
            while self._send_pending:
                _settle_send(self._send_pending.popleft(), None, closed_error())
            while self._ack_pending:
                _settle_ack(self._ack_pending.popleft(), None, closed_error())
            idle = self._send_in_flight == 0 and self._ack_in_flight == 0
        if not idle:
            self._idle_event.wait()


class _SyncRegistry:
    def __init__(self, transport: SyncTransport) -> None:
        self._transport = transport
        self._lock = threading.Lock()
        self._batchers: dict[str, _SyncQueuePathBatcher] = {}
        self._closed = False

    def get(
        self,
        key: str,
        send_path: str,
        batch_path: str,
        ack_path: str,
        ack_batch_path: str,
        scope: str,
        db_key: str,
    ) -> _SyncQueuePathBatcher:
        with self._lock:
            if self._closed:
                raise closed_error()
            batcher = self._batchers.get(key)
            if batcher is None:
                def on_idle() -> None:
                    with self._lock:
                        if self._batchers.get(key) is batcher:
                            self._batchers.pop(key, None)

                batcher = _SyncQueuePathBatcher(
                    self._transport, send_path, batch_path, ack_path, ack_batch_path, scope, db_key, on_idle
                )
                self._batchers[key] = batcher
            return batcher

    def close(self) -> None:
        with self._lock:
            self._closed = True
            batchers = list(self._batchers.values())
            self._batchers.clear()
        for batcher in batchers:
            batcher.close()


_SYNC_REGISTRIES: weakref.WeakKeyDictionary[SyncTransport, _SyncRegistry] = weakref.WeakKeyDictionary()
_SYNC_AUTO_BATCH: weakref.WeakKeyDictionary[SyncTransport, bool] = weakref.WeakKeyDictionary()
_REGISTRY_LOCK = threading.Lock()


def set_sync_auto_batch(transport: SyncTransport, enabled: bool) -> None:
    _SYNC_AUTO_BATCH[transport] = enabled


def get_sync_auto_batch(transport: SyncTransport) -> bool:
    return _SYNC_AUTO_BATCH.get(transport, True)


def get_sync_batcher(
    transport: SyncTransport,
    key: str,
    send_path: str,
    batch_path: str,
    ack_path: str,
    ack_batch_path: str,
    scope: str,
    db_key: str,
) -> _SyncQueuePathBatcher:
    with _REGISTRY_LOCK:
        reg = _SYNC_REGISTRIES.get(transport)
        if reg is None:
            reg = _SyncRegistry(transport)
            _SYNC_REGISTRIES[transport] = reg
    return reg.get(key, send_path, batch_path, ack_path, ack_batch_path, scope, db_key)


def close_sync_queue_batchers(transport: SyncTransport) -> None:
    with _REGISTRY_LOCK:
        reg = _SYNC_REGISTRIES.get(transport)
        if reg is None:
            reg = _SyncRegistry(transport)
            _SYNC_REGISTRIES[transport] = reg
    reg.close()
