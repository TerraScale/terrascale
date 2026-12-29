from __future__ import annotations

import asyncio
import weakref
from collections import deque
from dataclasses import dataclass
from typing import Any

from .errors import TerraScaleError
from .queue_batcher import (
    FALLBACK_CONCURRENCY,
    QUEUE_AUTO_BATCH_MAX_BYTES,
    QUEUE_AUTO_BATCH_MAX_IN_FLIGHT,
    auth_key_for,
    clone_error,
    closed_error,
    is_batch_content_error,
    lease_lost_error,
    options_for_auth,
)
from .queue_models import MAX_QUEUE_BATCH, QueueMutation, QueueSent
from .transport import AsyncTransport


@dataclass(slots=True)
class _AsyncSendItem:
    payload: bytes
    idempotent: bool
    auth_key: str | None
    future: asyncio.Future[QueueSent]
    dispatched: bool = False


@dataclass(slots=True)
class _AsyncAckItem:
    msg_id: str
    lease: str
    payload: bytes
    auth_key: str | None
    future: asyncio.Future[QueueMutation]
    dispatched: bool = False


class _AsyncQueuePathBatcher:
    def __init__(
        self,
        transport: AsyncTransport,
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
        self._send_pending: deque[_AsyncSendItem] = deque()
        self._ack_pending: deque[_AsyncAckItem] = deque()
        self._tasks: set[asyncio.Task[None]] = set()
        self._send_in_flight = 0
        self._ack_in_flight = 0
        self._send_scheduled = False
        self._ack_scheduled = False
        self._closed = False
        self._idle_event: asyncio.Event | None = None

    def _is_idle(self) -> bool:
        return (
            self._send_in_flight == 0
            and self._ack_in_flight == 0
            and not self._send_pending
            and not self._ack_pending
            and not self._send_scheduled
            and not self._ack_scheduled
        )

    def _wait_idle_event(self) -> asyncio.Event:
        if self._idle_event is None:
            self._idle_event = asyncio.Event()
        if self._is_idle():
            self._idle_event.set()
        else:
            self._idle_event.clear()
        return self._idle_event

    def _check_idle(self) -> None:
        if self._is_idle():
            if self._idle_event is not None:
                self._idle_event.set()
            self._on_idle()

    def _spawn(self, coro: Any) -> None:
        task = asyncio.create_task(coro)
        self._tasks.add(task)
        task.add_done_callback(self._tasks.discard)

    def _schedule_send(self) -> None:
        if self._send_scheduled or self._send_in_flight >= QUEUE_AUTO_BATCH_MAX_IN_FLIGHT:
            return
        self._send_scheduled = True
        asyncio.get_running_loop().call_soon(self._on_send_tick)

    def _on_send_tick(self) -> None:
        self._send_scheduled = False
        self._flush_sends()

    def _schedule_ack(self) -> None:
        if self._ack_scheduled or self._ack_in_flight >= QUEUE_AUTO_BATCH_MAX_IN_FLIGHT:
            return
        self._ack_scheduled = True
        asyncio.get_running_loop().call_soon(self._on_ack_tick)

    def _on_ack_tick(self) -> None:
        self._ack_scheduled = False
        self._flush_acks()

    def _pop_send_batch(self) -> list[_AsyncSendItem]:
        batch: list[_AsyncSendItem] = []
        batch_bytes = 14
        idempotent = False
        auth_key: str | None = None
        while self._send_pending and len(batch) < MAX_QUEUE_BATCH:
            nxt = self._send_pending[0]
            if nxt.future.cancelled() or nxt.future.done():
                self._send_pending.popleft()
                continue
            item_len = len(nxt.payload)
            if batch:
                if nxt.idempotent != idempotent or nxt.auth_key != auth_key:
                    break
                if batch_bytes + item_len + 1 > QUEUE_AUTO_BATCH_MAX_BYTES:
                    break
            else:
                idempotent = nxt.idempotent
                auth_key = nxt.auth_key
            self._send_pending.popleft()
            nxt.dispatched = True
            batch.append(nxt)
            batch_bytes += item_len + (1 if len(batch) > 1 else 0)
        return batch

    def _pop_ack_batch(self) -> list[_AsyncAckItem]:
        batch: list[_AsyncAckItem] = []
        batch_bytes = 14
        auth_key: str | None = None
        seen_ids: set[str] | None = None
        while self._ack_pending and len(batch) < MAX_QUEUE_BATCH:
            nxt = self._ack_pending[0]
            if nxt.future.cancelled() or nxt.future.done():
                self._ack_pending.popleft()
                continue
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
            self._ack_pending.popleft()
            nxt.dispatched = True
            batch.append(nxt)
            if seen_ids is not None:
                seen_ids.add(nxt.msg_id)
            batch_bytes += item_len + (1 if len(batch) > 1 else 0)
        return batch

    def _flush_sends(self) -> None:
        while self._send_in_flight < QUEUE_AUTO_BATCH_MAX_IN_FLIGHT:
            batch = self._pop_send_batch()
            if not batch:
                break
            self._send_in_flight += 1
            self._spawn(self._run_send_batch(batch))
        self._check_idle()

    def _flush_acks(self) -> None:
        while self._ack_in_flight < QUEUE_AUTO_BATCH_MAX_IN_FLIGHT:
            batch = self._pop_ack_batch()
            if not batch:
                break
            self._ack_in_flight += 1
            self._spawn(self._run_ack_batch(batch))
        self._check_idle()

    async def _run_send_batch(self, batch: list[_AsyncSendItem]) -> None:
        try:
            if len(batch) == 1:
                item = batch[0]
                opts = options_for_auth(self._transport, item.auth_key)
                try:
                    raw = await self._transport.fast_post(
                        self._send_path, self._scope, self._db_key, item.payload, idempotent=item.idempotent, options=opts
                    )
                    if not item.future.done():
                        item.future.set_result(QueueSent.from_dict(raw))
                except BaseException as exc:
                    if not item.future.done():
                        item.future.set_exception(exc)
                return
            body = b'{"messages":[' + b",".join(it.payload for it in batch) + b"]}"
            idempotent = batch[0].idempotent
            opts = options_for_auth(self._transport, batch[0].auth_key)
            try:
                raw = await self._transport.fast_post(
                    self._batch_path, self._scope, self._db_key, body, idempotent=idempotent, options=opts
                )
            except TerraScaleError as exc:
                if is_batch_content_error(exc):
                    sem = asyncio.Semaphore(FALLBACK_CONCURRENCY)

                    async def send_one(it: _AsyncSendItem) -> None:
                        if it.future.done():
                            return
                        async with sem:
                            if it.future.done():
                                return
                            it_opts = options_for_auth(self._transport, it.auth_key)
                            try:
                                res = await self._transport.fast_post(
                                    self._send_path, self._scope, self._db_key, it.payload, idempotent=it.idempotent, options=it_opts
                                )
                                if not it.future.done():
                                    it.future.set_result(QueueSent.from_dict(res))
                            except BaseException as inner:
                                if not it.future.done():
                                    it.future.set_exception(inner)

                    await asyncio.gather(*(send_one(it) for it in batch))
                    return
                for item in batch:
                    if not item.future.done():
                        item.future.set_exception(clone_error(exc))
                return
            except BaseException as exc:
                err = TerraScaleError("network", "network_error", str(exc), retryable=False, outcome_unknown=not idempotent)
                for item in batch:
                    if not item.future.done():
                        item.future.set_exception(clone_error(err))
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
                    if not item.future.done():
                        item.future.set_exception(clone_error(err))
                return
            for item, receipt in zip(batch, receipts):
                if not item.future.done():
                    item.future.set_result(QueueSent.from_dict(receipt))
        finally:
            self._send_in_flight -= 1
            self._flush_sends()

    async def _run_ack_batch(self, batch: list[_AsyncAckItem]) -> None:
        try:
            if len(batch) == 1:
                item = batch[0]
                opts = options_for_auth(self._transport, item.auth_key)
                try:
                    raw = await self._transport.fast_post(
                        self._ack_path, self._scope, self._db_key, item.payload, idempotent=False, options=opts
                    )
                    if not item.future.done():
                        item.future.set_result(QueueMutation.from_dict(raw))
                except BaseException as exc:
                    if not item.future.done():
                        item.future.set_exception(exc)
                return
            body = b'{"messages":[' + b",".join(it.payload for it in batch) + b"]}"
            opts = options_for_auth(self._transport, batch[0].auth_key)
            try:
                raw = await self._transport.fast_post(
                    self._ack_batch_path, self._scope, self._db_key, body, idempotent=False, options=opts
                )
            except TerraScaleError as exc:
                if is_batch_content_error(exc):
                    sem = asyncio.Semaphore(FALLBACK_CONCURRENCY)

                    async def ack_one(it: _AsyncAckItem) -> None:
                        if it.future.done():
                            return
                        async with sem:
                            if it.future.done():
                                return
                            it_opts = options_for_auth(self._transport, it.auth_key)
                            try:
                                res = await self._transport.fast_post(
                                    self._ack_path, self._scope, self._db_key, it.payload, idempotent=False, options=it_opts
                                )
                                if not it.future.done():
                                    it.future.set_result(QueueMutation.from_dict(res))
                            except BaseException as inner:
                                if not it.future.done():
                                    it.future.set_exception(inner)

                    await asyncio.gather(*(ack_one(it) for it in batch))
                    return
                for item in batch:
                    if not item.future.done():
                        item.future.set_exception(clone_error(exc))
                return
            except BaseException as exc:
                err = TerraScaleError("network", "network_error", str(exc), retryable=False, outcome_unknown=True)
                for item in batch:
                    if not item.future.done():
                        item.future.set_exception(clone_error(err))
                return
            raw_lost = raw.get("lost") if isinstance(raw, dict) else None
            lost_set = set(str(x) for x in raw_lost) if isinstance(raw_lost, list) and raw_lost else None
            for item in batch:
                if not item.future.done():
                    if lost_set is not None and item.msg_id in lost_set:
                        item.future.set_exception(lease_lost_error())
                    else:
                        item.future.set_result(QueueMutation(id=item.msg_id))
        finally:
            self._ack_in_flight -= 1
            self._flush_acks()

    async def send(self, payload: bytes, idempotent: bool) -> QueueSent:
        if self._closed:
            raise closed_error()
        auth_key = auth_key_for(self._transport)
        if self._send_in_flight == 0 and not self._send_pending:
            self._send_in_flight = 1
            opts = options_for_auth(self._transport, auth_key)
            try:
                raw = await self._transport.fast_post(
                    self._send_path, self._scope, self._db_key, payload, idempotent=idempotent, options=opts
                )
                return QueueSent.from_dict(raw)
            finally:
                self._send_in_flight -= 1
                self._flush_sends()
        loop = asyncio.get_running_loop()
        fut: asyncio.Future[QueueSent] = loop.create_future()
        item = _AsyncSendItem(payload=payload, idempotent=idempotent, auth_key=auth_key, future=fut)
        self._send_pending.append(item)
        if self._send_in_flight < QUEUE_AUTO_BATCH_MAX_IN_FLIGHT and len(self._send_pending) >= MAX_QUEUE_BATCH:
            self._flush_sends()
        else:
            self._schedule_send()
        return await asyncio.shield(fut)

    async def ack(self, msg_id: str, lease: str, payload: bytes) -> QueueMutation:
        if self._closed:
            raise closed_error()
        auth_key = auth_key_for(self._transport)
        if self._ack_in_flight == 0 and not self._ack_pending:
            self._ack_in_flight = 1
            opts = options_for_auth(self._transport, auth_key)
            try:
                raw = await self._transport.fast_post(
                    self._ack_path, self._scope, self._db_key, payload, idempotent=False, options=opts
                )
                return QueueMutation.from_dict(raw)
            finally:
                self._ack_in_flight -= 1
                self._flush_acks()
        loop = asyncio.get_running_loop()
        fut: asyncio.Future[QueueMutation] = loop.create_future()
        item = _AsyncAckItem(msg_id=msg_id, lease=lease, payload=payload, auth_key=auth_key, future=fut)
        self._ack_pending.append(item)
        if self._ack_in_flight < QUEUE_AUTO_BATCH_MAX_IN_FLIGHT and len(self._ack_pending) >= MAX_QUEUE_BATCH:
            self._flush_acks()
        else:
            self._schedule_ack()
        return await asyncio.shield(fut)

    async def aclose(self) -> None:
        self._closed = True
        self._flush_sends()
        self._flush_acks()
        while self._tasks or not self._is_idle():
            if self._tasks:
                tasks = list(self._tasks)
                await asyncio.gather(*tasks, return_exceptions=True)
            elif not self._is_idle():
                await self._wait_idle_event().wait()


class _AsyncRegistry:
    def __init__(self, transport: AsyncTransport) -> None:
        self._transport = transport
        self._batchers: dict[tuple[int, str], _AsyncQueuePathBatcher] = {}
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
    ) -> _AsyncQueuePathBatcher:
        if self._closed:
            raise closed_error()
        loop_id = id(asyncio.get_running_loop())
        bucket_key = (loop_id, key)
        batcher = self._batchers.get(bucket_key)
        if batcher is None:
            def on_idle() -> None:
                if self._batchers.get(bucket_key) is batcher:
                    self._batchers.pop(bucket_key, None)

            batcher = _AsyncQueuePathBatcher(
                self._transport, send_path, batch_path, ack_path, ack_batch_path, scope, db_key, on_idle
            )
            self._batchers[bucket_key] = batcher
        return batcher

    async def aclose(self) -> None:
        self._closed = True
        batchers = list(self._batchers.values())
        self._batchers.clear()
        if batchers:
            await asyncio.gather(*(b.aclose() for b in batchers), return_exceptions=True)


_ASYNC_REGISTRIES: weakref.WeakKeyDictionary[AsyncTransport, _AsyncRegistry] = weakref.WeakKeyDictionary()
_ASYNC_AUTO_BATCH: weakref.WeakKeyDictionary[AsyncTransport, bool] = weakref.WeakKeyDictionary()


def set_async_auto_batch(transport: AsyncTransport, enabled: bool) -> None:
    _ASYNC_AUTO_BATCH[transport] = enabled


def get_async_auto_batch(transport: AsyncTransport) -> bool:
    return _ASYNC_AUTO_BATCH.get(transport, True)


def get_async_batcher(
    transport: AsyncTransport,
    key: str,
    send_path: str,
    batch_path: str,
    ack_path: str,
    ack_batch_path: str,
    scope: str,
    db_key: str,
) -> _AsyncQueuePathBatcher:
    reg = _ASYNC_REGISTRIES.get(transport)
    if reg is None:
        reg = _AsyncRegistry(transport)
        _ASYNC_REGISTRIES[transport] = reg
    return reg.get(key, send_path, batch_path, ack_path, ack_batch_path, scope, db_key)


async def close_async_queue_batchers(transport: AsyncTransport) -> None:
    reg = _ASYNC_REGISTRIES.get(transport)
    if reg is None:
        reg = _AsyncRegistry(transport)
        _ASYNC_REGISTRIES[transport] = reg
    await reg.aclose()
