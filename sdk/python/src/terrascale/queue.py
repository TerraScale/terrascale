from __future__ import annotations

import asyncio
import json
import threading
from collections.abc import Callable, Mapping, Sequence
from datetime import datetime
from typing import Any

from .cache import bookmark_scope, database_route_key
from .errors import TerraScaleError
from .paths import append_segment, append_static
from .queue_batcher import get_sync_auto_batch, get_sync_batcher
from .queue_batcher_async import get_async_auto_batch, get_async_batcher
from .queue_consume import AsyncQueueHandler, QueueHandler, RetryDelayFn, consume_queue
from .queue_consume_async import consume_queue_async
from .queue_messages import (
    AsyncQueueMessage,
    LeaseInput,
    QueueMessage,
)
from .queue_messages import can_auto_batch as _can_auto_batch
from .queue_messages import can_retry_send as _can_retry_send
from .queue_messages import encode_ack_batch_body as _encode_ack_batch_body
from .queue_messages import encode_ack_pairs as _encode_ack_pairs
from .queue_messages import encode_ack_single_body as _encode_ack_single_body
from .queue_messages import encode_batch_body as _encode_batch_body
from .queue_messages import receive_options as _receive_options
from .queue_messages import unwrap_list_field as _unwrap_list_field
from .queue_messages import validate_browse as _validate_browse
from .queue_messages import validate_retry as _validate_retry
from .queue_metrics_models import QueueErrorsResult, QueueMetrics
from .queue_models import (
    DEFAULT_CONSUME_WAIT_MS,
    MAX_QUEUE_ACK_BATCH,
    MAX_VISIBILITY_SECONDS,
    QUEUE_METRICS_RANGES,
    QUEUE_PURGE_STATES,
    QueueAckBatchResult,
    QueueConsumeSummary,
    QueueDeletedResult,
    QueueMessageInfo,
    QueueMessagesPage,
    QueueMutation,
    QueuePurgeResult,
    QueueRateLimit,
    QueueReleaseResult,
    QueueReplayResult,
    QueueSendItem,
    QueueSent,
    QueueStats,
    build_config_payload,
    build_purge_dead_payload,
    build_receive_payload,
    build_replay_payload,
    check_int_range,
    encode_send_payload_bytes,
    extract_lease_pair,
    validate_queue_name,
)
from .transport import AsyncTransport, RequestOptions, SyncTransport

__all__ = ["AsyncQueueHandle", "AsyncQueueMessage", "QueueHandle", "QueueMessage"]


def _exchange_payload(limit: int | None, wait_ms: int | None, visibility_seconds: int | None, messages: Sequence[LeaseInput]) -> bytes:
    if len(messages) > MAX_QUEUE_ACK_BATCH:
        raise TerraScaleError("invalid", "validation_error", f"An ack batch holds at most {MAX_QUEUE_ACK_BATCH} messages.")
    body: dict[str, Any] = build_receive_payload(limit, wait_ms, visibility_seconds)
    pairs = [extract_lease_pair(item) for item in messages]
    if pairs:
        body["ack"] = [{"id": msg_id, "lease": msg_lease} for msg_id, msg_lease in pairs]
    return json.dumps(body, separators=(",", ":"), ensure_ascii=False).encode("utf-8")


def _settled(raw: Any) -> QueueAckBatchResult:
    return QueueAckBatchResult.from_dict({"acknowledged": raw.get("acknowledged") or 0, "lost": raw.get("lost") or []})


def _receive_payload_bytes(limit: int | None, wait_ms: int | None, visibility_seconds: int | None) -> bytes:
    body = build_receive_payload(limit, wait_ms, visibility_seconds)
    if visibility_seconds is None and limit is not None and wait_ms is not None:
        return f'{{"limit":{limit},"waitMs":{wait_ms}}}'.encode("ascii")
    return json.dumps(body, separators=(",", ":")).encode("utf-8") if body else b"{}"


class QueueHandle:
    __slots__ = (
        "_ack_batch_path",
        "_ack_path",
        "_auto_batch",
        "_base_path",
        "_batch_path",
        "_db_key",
        "_extend_path",
        "_messages_path",
        "_purge_path",
        "_receive_path",
        "_replay_path",
        "_retry_path",
        "_scope",
        "_send_path",
        "_transport",
        "name",
    )

    def __init__(self, transport: SyncTransport, queues_path: str, name: str, *, auto_batch: bool | None = None) -> None:
        validate_queue_name(name)
        self._transport = transport
        self.name = name
        self._auto_batch = get_sync_auto_batch(transport) if auto_batch is None else auto_batch
        base = append_segment(queues_path, name)
        self._scope = bookmark_scope(base)
        self._db_key = database_route_key(base) or ""
        self._base_path = base
        self._send_path = append_static(base, "/send")
        self._batch_path = append_static(base, "/batch")
        self._receive_path = append_static(base, "/receive")
        self._ack_path = append_static(base, "/ack")
        self._ack_batch_path = append_static(base, "/ack/batch")
        self._retry_path = append_static(base, "/retry")
        self._extend_path = append_static(base, "/extend")
        self._messages_path = append_static(base, "/messages")
        self._replay_path = append_static(base, "/replay")
        self._purge_path = append_static(base, "/purge")

    def get(self, *, options: RequestOptions | None = None) -> QueueStats:
        return QueueStats.from_dict(self._transport.json("GET", self._base_path, options=options))

    def get_with_dead_reasons(self, *, options: RequestOptions | None = None) -> QueueStats:
        return QueueStats.from_dict(self._transport.json("GET", self._base_path, query={"deadReasons": "true"}, options=options))

    def configure(
        self,
        *,
        max_attempts: int | None = None,
        visibility_seconds: int | None = None,
        paused: bool | None = None,
        deduplication_seconds: int | None = None,
        content_deduplication: bool | None = None,
        drop_expired: bool | None = None,
        max_in_flight: int | None = None,
        rate_limit: QueueRateLimit | None = None,
        options: RequestOptions | None = None,
    ) -> QueueStats:
        body = build_config_payload(
            max_attempts,
            visibility_seconds,
            paused=paused,
            deduplication_seconds=deduplication_seconds,
            content_deduplication=content_deduplication,
            drop_expired=drop_expired,
            max_in_flight=max_in_flight,
            rate_limit=rate_limit,
        )
        return QueueStats.from_dict(self._transport.json("PATCH", self._base_path, json_body=body, idempotent=True, options=options))

    def delete(self, *, force: bool = False, options: RequestOptions | None = None) -> QueueDeletedResult:
        query = {"force": "true"} if force else None
        return QueueDeletedResult.from_dict(self._transport.json("DELETE", self._base_path, query=query, idempotent=True, options=options))

    def send(
        self,
        body: Any,
        *,
        delay_ms: int | None = None,
        deliver_at: str | datetime | None = None,
        deduplication_id: str | None = None,
        group: str | None = None,
        tenant: str | None = None,
        on_duplicate: str | None = None,
        priority: int | None = None,
        expires_in_ms: int | None = None,
        options: RequestOptions | None = None,
    ) -> QueueSent:
        payload = encode_send_payload_bytes(
            body,
            delay_ms=delay_ms,
            deliver_at=deliver_at,
            deduplication_id=deduplication_id,
            group=group,
            tenant=tenant,
            on_duplicate=on_duplicate,
            priority=priority,
            expires_in_ms=expires_in_ms,
        )
        idempotent = deduplication_id is not None and on_duplicate != "replace"
        if self._auto_batch and _can_auto_batch(options):
            batcher = get_sync_batcher(
                self._transport,
                self._base_path,
                self._send_path,
                self._batch_path,
                self._ack_path,
                self._ack_batch_path,
                self._scope,
                self._db_key,
            )
            return batcher.send(payload, idempotent)
        raw = self._transport.fast_post(self._send_path, self._scope, self._db_key, payload, idempotent=idempotent, options=options)
        return QueueSent.from_dict(raw)

    def send_batch(
        self,
        messages: Sequence[QueueSendItem | Mapping[str, Any]],
        *,
        options: RequestOptions | None = None,
    ) -> list[QueueSent]:
        payload = _encode_batch_body(messages)
        idempotent = all(_can_retry_send(item) for item in messages)
        raw = self._transport.fast_post(self._batch_path, self._scope, self._db_key, payload, idempotent=idempotent, options=options)
        return [QueueSent.from_dict(item) for item in _unwrap_list_field(raw, "messages")]

    def receive(
        self,
        *,
        limit: int | None = None,
        wait_ms: int | None = None,
        visibility_seconds: int | None = None,
        options: RequestOptions | None = None,
    ) -> list[QueueMessage]:
        payload = _receive_payload_bytes(limit, wait_ms, visibility_seconds)
        raw = self._transport.fast_post(
            self._receive_path,
            self._scope,
            self._db_key,
            payload,
            idempotent=False,
            options=_receive_options(wait_ms, options),
        )
        return [QueueMessage(self, item) for item in _unwrap_list_field(raw, "messages")]

    def ack_and_receive(
        self,
        messages: Sequence[LeaseInput],
        *,
        limit: int | None = None,
        wait_ms: int | None = None,
        visibility_seconds: int | None = None,
        options: RequestOptions | None = None,
    ) -> tuple[list[QueueMessage], QueueAckBatchResult]:
        payload = _exchange_payload(limit, wait_ms, visibility_seconds, messages)
        raw = self._transport.fast_post(
            self._receive_path, self._scope, self._db_key, payload, idempotent=False, options=_receive_options(wait_ms, options)
        )
        return [QueueMessage(self, item) for item in _unwrap_list_field(raw, "messages")], _settled(raw)

    def cancel(self, message_id: str, *, options: RequestOptions | None = None) -> QueueMutation:
        if not isinstance(message_id, str) or message_id == "":
            raise TerraScaleError("invalid", "validation_error", "Message id must not be empty.")
        return QueueMutation.from_dict(self._transport.json("DELETE", append_segment(self._messages_path, message_id), options=options))

    def pause(self, *, options: RequestOptions | None = None) -> QueueStats:
        return self.configure(paused=True, options=options)

    def resume(self, *, options: RequestOptions | None = None) -> QueueStats:
        return self.configure(paused=False, options=options)

    def ack(
        self,
        message: LeaseInput,
        lease: str | None = None,
        *,
        options: RequestOptions | None = None,
    ) -> QueueMutation:
        msg_id, msg_lease = extract_lease_pair(message, lease)
        payload = _encode_ack_single_body(msg_id, msg_lease)
        if self._auto_batch and _can_auto_batch(options):
            batcher = get_sync_batcher(
                self._transport,
                self._base_path,
                self._send_path,
                self._batch_path,
                self._ack_path,
                self._ack_batch_path,
                self._scope,
                self._db_key,
            )
            return batcher.ack(msg_id, msg_lease, payload)
        raw = self._transport.fast_post(self._ack_path, self._scope, self._db_key, payload, idempotent=False, options=options)
        return QueueMutation.from_dict(raw)

    def _ack_batch_pairs(self, pairs: Sequence[tuple[str, str]]) -> QueueAckBatchResult:
        raw = self._transport.fast_post(
            self._ack_batch_path,
            self._scope,
            self._db_key,
            _encode_ack_pairs(pairs),
            idempotent=False,
        )
        return QueueAckBatchResult.from_dict(raw)

    def ack_batch(
        self,
        messages: Sequence[LeaseInput],
        *,
        options: RequestOptions | None = None,
    ) -> QueueAckBatchResult:
        payload = _encode_ack_batch_body(messages)
        raw = self._transport.fast_post(self._ack_batch_path, self._scope, self._db_key, payload, idempotent=False, options=options)
        return QueueAckBatchResult.from_dict(raw)

    def release(self, messages: Sequence[LeaseInput], *, options: RequestOptions | None = None) -> QueueReleaseResult:
        payload = _encode_ack_batch_body(messages)
        path = append_static(self._base_path, "/release")
        raw = self._transport.fast_post(path, self._scope, self._db_key, payload, idempotent=False, options=options)
        return QueueReleaseResult.from_dict(raw)

    def retry(
        self,
        message: LeaseInput,
        lease: str | None = None,
        *,
        delay_ms: int | None = None,
        error: str | None = None,
        options: RequestOptions | None = None,
    ) -> QueueMutation:
        msg_id, msg_lease = extract_lease_pair(message, lease)
        body: dict[str, Any] = {"id": msg_id, "lease": msg_lease}
        body.update(_validate_retry(delay_ms, error))
        payload = json.dumps(body, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
        raw = self._transport.fast_post(self._retry_path, self._scope, self._db_key, payload, idempotent=False, options=options)
        return QueueMutation.from_dict(raw)

    def extend(
        self,
        message: LeaseInput,
        lease: str | None = None,
        *,
        visibility_seconds: int | None = None,
        options: RequestOptions | None = None,
    ) -> QueueMutation:
        msg_id, msg_lease = extract_lease_pair(message, lease)
        check_int_range("visibility_seconds", visibility_seconds, 1, MAX_VISIBILITY_SECONDS)
        body: dict[str, Any] = {"id": msg_id, "lease": msg_lease}
        if visibility_seconds is not None:
            body["visibilitySeconds"] = visibility_seconds
        payload = json.dumps(body, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
        raw = self._transport.fast_post(self._extend_path, self._scope, self._db_key, payload, idempotent=False, options=options)
        return QueueMutation.from_dict(raw)

    def list_messages(
        self,
        *,
        state: str = "ready",
        limit: int | None = None,
        cursor: str | None = None,
        options: RequestOptions | None = None,
    ) -> QueueMessagesPage:
        query = _validate_browse(state, limit, cursor)
        return QueueMessagesPage.from_dict(self._transport.json("GET", self._messages_path, query=query, options=options))

    def get_message(self, message_id: str, *, options: RequestOptions | None = None) -> QueueMessageInfo:
        if not isinstance(message_id, str) or message_id == "":
            raise TerraScaleError("invalid", "validation_error", "Message id must not be empty.")
        return QueueMessageInfo.from_dict(self._transport.json("GET", append_segment(self._messages_path, message_id), options=options))

    def replay(
        self,
        *,
        id: str | None = None,
        ids: Sequence[str] | None = None,
        all: bool = False,
        options: RequestOptions | None = None,
    ) -> QueueReplayResult:
        body = build_replay_payload(id, ids, all)
        return QueueReplayResult.from_dict(self._transport.json("POST", self._replay_path, json_body=body, idempotent=False, options=options))

    def purge(self, state: str, *, options: RequestOptions | None = None) -> QueuePurgeResult:
        if state not in QUEUE_PURGE_STATES:
            raise TerraScaleError("invalid", "validation_error", "state must be one of ready, delayed or dead.")
        return QueuePurgeResult.from_dict(self._transport.json("POST", self._purge_path, json_body={"state": state}, idempotent=False, options=options))

    def purge_dead(self, older_than_seconds: int, *, limit: int | None = None, options: RequestOptions | None = None) -> QueuePurgeResult:
        body = build_purge_dead_payload(older_than_seconds, limit)
        return QueuePurgeResult.from_dict(self._transport.json("POST", self._purge_path, json_body=body, idempotent=False, options=options))

    def metrics(self, *, range: str | None = None, options: RequestOptions | None = None) -> QueueMetrics:
        if range is not None and range not in QUEUE_METRICS_RANGES:
            raise TerraScaleError("invalid", "validation_error", "range must be one of 1h, 24h, 7d or 30d.")
        query = {"range": range} if range is not None else None
        return QueueMetrics.from_dict(self._transport.json("GET", append_static(self._base_path, "/metrics"), query=query, options=options))

    def errors(self, *, options: RequestOptions | None = None) -> QueueErrorsResult:
        return QueueErrorsResult.from_dict(self._transport.json("GET", append_static(self._base_path, "/errors"), options=options))

    def consume(
        self,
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
        return consume_queue(
            self,
            handler,
            concurrency=concurrency,
            wait_ms=wait_ms,
            visibility_seconds=visibility_seconds,
            auto_extend=auto_extend,
            max_messages=max_messages,
            prefetch=prefetch,
            max_ack_batch=max_ack_batch,
            retry_delay_ms=retry_delay_ms,
            stop_event=stop_event,
            on_error=on_error,
            on_handler_error=on_handler_error,
        )


class AsyncQueueHandle:
    __slots__ = (
        "_ack_batch_path",
        "_ack_path",
        "_auto_batch",
        "_base_path",
        "_batch_path",
        "_db_key",
        "_extend_path",
        "_messages_path",
        "_purge_path",
        "_receive_path",
        "_replay_path",
        "_retry_path",
        "_scope",
        "_send_path",
        "_transport",
        "name",
    )

    def __init__(self, transport: AsyncTransport, queues_path: str, name: str, *, auto_batch: bool | None = None) -> None:
        validate_queue_name(name)
        self._transport = transport
        self.name = name
        self._auto_batch = get_async_auto_batch(transport) if auto_batch is None else auto_batch
        base = append_segment(queues_path, name)
        self._scope = bookmark_scope(base)
        self._db_key = database_route_key(base) or ""
        self._base_path = base
        self._send_path = append_static(base, "/send")
        self._batch_path = append_static(base, "/batch")
        self._receive_path = append_static(base, "/receive")
        self._ack_path = append_static(base, "/ack")
        self._ack_batch_path = append_static(base, "/ack/batch")
        self._retry_path = append_static(base, "/retry")
        self._extend_path = append_static(base, "/extend")
        self._messages_path = append_static(base, "/messages")
        self._replay_path = append_static(base, "/replay")
        self._purge_path = append_static(base, "/purge")

    async def get(self, *, options: RequestOptions | None = None) -> QueueStats:
        return QueueStats.from_dict(await self._transport.json("GET", self._base_path, options=options))

    async def get_with_dead_reasons(self, *, options: RequestOptions | None = None) -> QueueStats:
        return QueueStats.from_dict(await self._transport.json("GET", self._base_path, query={"deadReasons": "true"}, options=options))

    async def configure(
        self,
        *,
        max_attempts: int | None = None,
        visibility_seconds: int | None = None,
        paused: bool | None = None,
        deduplication_seconds: int | None = None,
        content_deduplication: bool | None = None,
        drop_expired: bool | None = None,
        max_in_flight: int | None = None,
        rate_limit: QueueRateLimit | None = None,
        options: RequestOptions | None = None,
    ) -> QueueStats:
        body = build_config_payload(
            max_attempts,
            visibility_seconds,
            paused=paused,
            deduplication_seconds=deduplication_seconds,
            content_deduplication=content_deduplication,
            drop_expired=drop_expired,
            max_in_flight=max_in_flight,
            rate_limit=rate_limit,
        )
        return QueueStats.from_dict(await self._transport.json("PATCH", self._base_path, json_body=body, idempotent=True, options=options))

    async def delete(self, *, force: bool = False, options: RequestOptions | None = None) -> QueueDeletedResult:
        query = {"force": "true"} if force else None
        return QueueDeletedResult.from_dict(await self._transport.json("DELETE", self._base_path, query=query, idempotent=True, options=options))

    async def send(
        self,
        body: Any,
        *,
        delay_ms: int | None = None,
        deliver_at: str | datetime | None = None,
        deduplication_id: str | None = None,
        group: str | None = None,
        tenant: str | None = None,
        on_duplicate: str | None = None,
        priority: int | None = None,
        expires_in_ms: int | None = None,
        options: RequestOptions | None = None,
    ) -> QueueSent:
        payload = encode_send_payload_bytes(
            body,
            delay_ms=delay_ms,
            deliver_at=deliver_at,
            deduplication_id=deduplication_id,
            group=group,
            tenant=tenant,
            on_duplicate=on_duplicate,
            priority=priority,
            expires_in_ms=expires_in_ms,
        )
        idempotent = deduplication_id is not None and on_duplicate != "replace"
        if self._auto_batch and _can_auto_batch(options):
            batcher = get_async_batcher(
                self._transport,
                self._base_path,
                self._send_path,
                self._batch_path,
                self._ack_path,
                self._ack_batch_path,
                self._scope,
                self._db_key,
            )
            return await batcher.send(payload, idempotent)
        raw = await self._transport.fast_post(self._send_path, self._scope, self._db_key, payload, idempotent=idempotent, options=options)
        return QueueSent.from_dict(raw)

    async def send_batch(
        self,
        messages: Sequence[QueueSendItem | Mapping[str, Any]],
        *,
        options: RequestOptions | None = None,
    ) -> list[QueueSent]:
        payload = _encode_batch_body(messages)
        idempotent = all(_can_retry_send(item) for item in messages)
        raw = await self._transport.fast_post(self._batch_path, self._scope, self._db_key, payload, idempotent=idempotent, options=options)
        return [QueueSent.from_dict(item) for item in _unwrap_list_field(raw, "messages")]

    async def receive(
        self,
        *,
        limit: int | None = None,
        wait_ms: int | None = None,
        visibility_seconds: int | None = None,
        options: RequestOptions | None = None,
    ) -> list[AsyncQueueMessage]:
        payload = _receive_payload_bytes(limit, wait_ms, visibility_seconds)
        raw = await self._transport.fast_post(
            self._receive_path,
            self._scope,
            self._db_key,
            payload,
            idempotent=False,
            options=_receive_options(wait_ms, options),
        )
        return [AsyncQueueMessage(self, item) for item in _unwrap_list_field(raw, "messages")]

    async def ack_and_receive(
        self,
        messages: Sequence[LeaseInput],
        *,
        limit: int | None = None,
        wait_ms: int | None = None,
        visibility_seconds: int | None = None,
        options: RequestOptions | None = None,
    ) -> tuple[list[AsyncQueueMessage], QueueAckBatchResult]:
        payload = _exchange_payload(limit, wait_ms, visibility_seconds, messages)
        raw = await self._transport.fast_post(
            self._receive_path, self._scope, self._db_key, payload, idempotent=False, options=_receive_options(wait_ms, options)
        )
        return [AsyncQueueMessage(self, item) for item in _unwrap_list_field(raw, "messages")], _settled(raw)

    async def cancel(self, message_id: str, *, options: RequestOptions | None = None) -> QueueMutation:
        if not isinstance(message_id, str) or message_id == "":
            raise TerraScaleError("invalid", "validation_error", "Message id must not be empty.")
        return QueueMutation.from_dict(await self._transport.json("DELETE", append_segment(self._messages_path, message_id), options=options))

    async def pause(self, *, options: RequestOptions | None = None) -> QueueStats:
        return await self.configure(paused=True, options=options)

    async def resume(self, *, options: RequestOptions | None = None) -> QueueStats:
        return await self.configure(paused=False, options=options)

    async def ack(
        self,
        message: LeaseInput,
        lease: str | None = None,
        *,
        options: RequestOptions | None = None,
    ) -> QueueMutation:
        msg_id, msg_lease = extract_lease_pair(message, lease)
        payload = _encode_ack_single_body(msg_id, msg_lease)
        if self._auto_batch and _can_auto_batch(options):
            batcher = get_async_batcher(
                self._transport,
                self._base_path,
                self._send_path,
                self._batch_path,
                self._ack_path,
                self._ack_batch_path,
                self._scope,
                self._db_key,
            )
            return await batcher.ack(msg_id, msg_lease, payload)
        raw = await self._transport.fast_post(self._ack_path, self._scope, self._db_key, payload, idempotent=False, options=options)
        return QueueMutation.from_dict(raw)

    async def _ack_batch_pairs(self, pairs: Sequence[tuple[str, str]]) -> QueueAckBatchResult:
        raw = await self._transport.fast_post(
            self._ack_batch_path,
            self._scope,
            self._db_key,
            _encode_ack_pairs(pairs),
            idempotent=False,
        )
        return QueueAckBatchResult.from_dict(raw)

    async def ack_batch(
        self,
        messages: Sequence[LeaseInput],
        *,
        options: RequestOptions | None = None,
    ) -> QueueAckBatchResult:
        payload = _encode_ack_batch_body(messages)
        raw = await self._transport.fast_post(self._ack_batch_path, self._scope, self._db_key, payload, idempotent=False, options=options)
        return QueueAckBatchResult.from_dict(raw)

    async def release(self, messages: Sequence[LeaseInput], *, options: RequestOptions | None = None) -> QueueReleaseResult:
        payload = _encode_ack_batch_body(messages)
        path = append_static(self._base_path, "/release")
        raw = await self._transport.fast_post(path, self._scope, self._db_key, payload, idempotent=False, options=options)
        return QueueReleaseResult.from_dict(raw)

    async def retry(
        self,
        message: LeaseInput,
        lease: str | None = None,
        *,
        delay_ms: int | None = None,
        error: str | None = None,
        options: RequestOptions | None = None,
    ) -> QueueMutation:
        msg_id, msg_lease = extract_lease_pair(message, lease)
        body: dict[str, Any] = {"id": msg_id, "lease": msg_lease}
        body.update(_validate_retry(delay_ms, error))
        payload = json.dumps(body, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
        raw = await self._transport.fast_post(self._retry_path, self._scope, self._db_key, payload, idempotent=False, options=options)
        return QueueMutation.from_dict(raw)

    async def extend(
        self,
        message: LeaseInput,
        lease: str | None = None,
        *,
        visibility_seconds: int | None = None,
        options: RequestOptions | None = None,
    ) -> QueueMutation:
        msg_id, msg_lease = extract_lease_pair(message, lease)
        check_int_range("visibility_seconds", visibility_seconds, 1, MAX_VISIBILITY_SECONDS)
        body: dict[str, Any] = {"id": msg_id, "lease": msg_lease}
        if visibility_seconds is not None:
            body["visibilitySeconds"] = visibility_seconds
        payload = json.dumps(body, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
        raw = await self._transport.fast_post(self._extend_path, self._scope, self._db_key, payload, idempotent=False, options=options)
        return QueueMutation.from_dict(raw)

    async def list_messages(
        self,
        *,
        state: str = "ready",
        limit: int | None = None,
        cursor: str | None = None,
        options: RequestOptions | None = None,
    ) -> QueueMessagesPage:
        query = _validate_browse(state, limit, cursor)
        return QueueMessagesPage.from_dict(await self._transport.json("GET", self._messages_path, query=query, options=options))

    async def get_message(self, message_id: str, *, options: RequestOptions | None = None) -> QueueMessageInfo:
        if not isinstance(message_id, str) or message_id == "":
            raise TerraScaleError("invalid", "validation_error", "Message id must not be empty.")
        return QueueMessageInfo.from_dict(await self._transport.json("GET", append_segment(self._messages_path, message_id), options=options))

    async def replay(
        self,
        *,
        id: str | None = None,
        ids: Sequence[str] | None = None,
        all: bool = False,
        options: RequestOptions | None = None,
    ) -> QueueReplayResult:
        body = build_replay_payload(id, ids, all)
        return QueueReplayResult.from_dict(await self._transport.json("POST", self._replay_path, json_body=body, idempotent=False, options=options))

    async def purge(self, state: str, *, options: RequestOptions | None = None) -> QueuePurgeResult:
        if state not in QUEUE_PURGE_STATES:
            raise TerraScaleError("invalid", "validation_error", "state must be one of ready, delayed or dead.")
        return QueuePurgeResult.from_dict(await self._transport.json("POST", self._purge_path, json_body={"state": state}, idempotent=False, options=options))

    async def purge_dead(self, older_than_seconds: int, *, limit: int | None = None, options: RequestOptions | None = None) -> QueuePurgeResult:
        body = build_purge_dead_payload(older_than_seconds, limit)
        return QueuePurgeResult.from_dict(await self._transport.json("POST", self._purge_path, json_body=body, idempotent=False, options=options))

    async def metrics(self, *, range: str | None = None, options: RequestOptions | None = None) -> QueueMetrics:
        if range is not None and range not in QUEUE_METRICS_RANGES:
            raise TerraScaleError("invalid", "validation_error", "range must be one of 1h, 24h, 7d or 30d.")
        query = {"range": range} if range is not None else None
        return QueueMetrics.from_dict(await self._transport.json("GET", append_static(self._base_path, "/metrics"), query=query, options=options))

    async def errors(self, *, options: RequestOptions | None = None) -> QueueErrorsResult:
        return QueueErrorsResult.from_dict(await self._transport.json("GET", append_static(self._base_path, "/errors"), options=options))

    async def consume(
        self,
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
        return await consume_queue_async(
            self,
            handler,
            concurrency=concurrency,
            wait_ms=wait_ms,
            visibility_seconds=visibility_seconds,
            auto_extend=auto_extend,
            max_messages=max_messages,
            prefetch=prefetch,
            max_ack_batch=max_ack_batch,
            retry_delay_ms=retry_delay_ms,
            stop_event=stop_event,
            on_error=on_error,
            on_handler_error=on_handler_error,
        )
