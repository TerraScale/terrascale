from __future__ import annotations

import asyncio
import json
import threading
from collections.abc import Awaitable, Callable, Mapping, Sequence
from dataclasses import replace
from datetime import datetime
from typing import TYPE_CHECKING, Any

from .cache import bookmark_scope, database_route_key
from .errors import TerraScaleError
from .paths import append_segment, append_static
from .queue_consume import (
    AsyncQueueHandler,
    QueueHandler,
    RetryDelayFn,
    consume_queue,
)
from .queue_consume_async import consume_queue_async
from .queue_models import (
    DEFAULT_CONSUME_WAIT_MS,
    MAX_QUEUE_ACK_BATCH,
    MAX_QUEUE_BATCH,
    MAX_QUEUE_BROWSE_LIMIT,
    MAX_VISIBILITY_SECONDS,
    QUEUE_MESSAGE_STATES,
    QUEUE_PURGE_STATES,
    RECEIVE_TIMEOUT_MARGIN_SECONDS,
    QueueAckBatchResult,
    QueueConsumeSummary,
    QueueDeletedResult,
    QueueDelivery,
    QueueLeaseRef,
    QueueMessageInfo,
    QueueMessagesPage,
    QueueMutation,
    QueuePurgeResult,
    QueueReplayResult,
    QueueSendItem,
    QueueSent,
    QueueStats,
    build_config_payload,
    build_receive_payload,
    build_replay_payload,
    check_int_range,
    encode_send_payload_bytes,
    extract_lease_pair,
    extract_send_item,
    validate_queue_name,
)
from .transport import AsyncTransport, RequestOptions, SyncTransport

if TYPE_CHECKING:
    LeaseInput = str | QueueLeaseRef | QueueDelivery | "QueueMessage" | "AsyncQueueMessage" | Mapping[str, Any] | tuple[str, str]


class QueueMessage:
    __slots__ = ("id", "body", "attempt", "enqueued_at", "lease", "expires_at", "group", "_queue")

    def __init__(self, queue: QueueHandle, raw: Mapping[str, Any]) -> None:
        self._queue = queue
        self.id = raw["id"]
        self.body: Any = raw.get("body")
        self.attempt = raw.get("attempt", 0)
        self.enqueued_at = raw.get("enqueuedAt", "")
        self.lease = raw["lease"]
        self.expires_at = raw.get("expiresAt", "")
        self.group: str | None = raw.get("group") or None

    def ack(self, *, options: RequestOptions | None = None) -> QueueMutation:
        return self._queue.ack(self.id, self.lease, options=options)

    def retry(
        self,
        *,
        delay_ms: int | None = None,
        error: str | None = None,
        options: RequestOptions | None = None,
    ) -> QueueMutation:
        return self._queue.retry(self.id, self.lease, delay_ms=delay_ms, error=error, options=options)

    def extend(
        self,
        *,
        visibility_seconds: int | None = None,
        options: RequestOptions | None = None,
    ) -> QueueMutation:
        return self._queue.extend(self.id, self.lease, visibility_seconds=visibility_seconds, options=options)

    def to_delivery(self) -> QueueDelivery:
        return QueueDelivery(
            id=self.id,
            body=self.body,
            attempt=self.attempt,
            enqueued_at=self.enqueued_at,
            lease=self.lease,
            expires_at=self.expires_at,
            group=self.group,
        )

    def __repr__(self) -> str:
        return f"QueueMessage(id={self.id!r}, attempt={self.attempt!r}, group={self.group!r})"


class AsyncQueueMessage:
    __slots__ = ("id", "body", "attempt", "enqueued_at", "lease", "expires_at", "group", "_queue")

    def __init__(self, queue: AsyncQueueHandle, raw: Mapping[str, Any]) -> None:
        self._queue = queue
        self.id = raw["id"]
        self.body: Any = raw.get("body")
        self.attempt = raw.get("attempt", 0)
        self.enqueued_at = raw.get("enqueuedAt", "")
        self.lease = raw["lease"]
        self.expires_at = raw.get("expiresAt", "")
        self.group: str | None = raw.get("group") or None

    async def ack(self, *, options: RequestOptions | None = None) -> QueueMutation:
        return await self._queue.ack(self.id, self.lease, options=options)

    async def retry(
        self,
        *,
        delay_ms: int | None = None,
        error: str | None = None,
        options: RequestOptions | None = None,
    ) -> QueueMutation:
        return await self._queue.retry(self.id, self.lease, delay_ms=delay_ms, error=error, options=options)

    async def extend(
        self,
        *,
        visibility_seconds: int | None = None,
        options: RequestOptions | None = None,
    ) -> QueueMutation:
        return await self._queue.extend(self.id, self.lease, visibility_seconds=visibility_seconds, options=options)

    def to_delivery(self) -> QueueDelivery:
        return QueueDelivery(
            id=self.id,
            body=self.body,
            attempt=self.attempt,
            enqueued_at=self.enqueued_at,
            lease=self.lease,
            expires_at=self.expires_at,
            group=self.group,
        )

    def __repr__(self) -> str:
        return f"AsyncQueueMessage(id={self.id!r}, attempt={self.attempt!r}, group={self.group!r})"


def _receive_options(wait_ms: int | None, options: RequestOptions | None) -> RequestOptions | None:
    if not wait_ms or wait_ms <= 0:
        return options
    if options is not None and options.timeout is not None:
        return options
    timeout = (wait_ms / 1000.0) + RECEIVE_TIMEOUT_MARGIN_SECONDS
    if options is None:
        return RequestOptions(timeout=timeout)
    return replace(options, timeout=timeout)


def _encode_batch_body(messages: Sequence[QueueSendItem | Mapping[str, Any]]) -> bytes:
    count = len(messages)
    if count == 0 or count > MAX_QUEUE_BATCH:
        raise TerraScaleError("invalid", "validation_error", f"A queue batch holds 1 to {MAX_QUEUE_BATCH} messages.")
    parts = [extract_send_item(item) for item in messages]
    return b'{"messages":[' + b",".join(parts) + b"]}"


def _encode_ack_pairs(pairs: Sequence[tuple[str, str]]) -> bytes:
    return json.dumps(
        {"messages": [{"id": msg_id, "lease": msg_lease} for msg_id, msg_lease in pairs]},
        separators=(",", ":"),
        ensure_ascii=False,
    ).encode("utf-8")


def _encode_ack_batch_body(messages: Sequence[LeaseInput]) -> bytes:
    count = len(messages)
    if count == 0 or count > MAX_QUEUE_ACK_BATCH:
        raise TerraScaleError("invalid", "validation_error", f"An ack batch holds 1 to {MAX_QUEUE_ACK_BATCH} messages.")
    return _encode_ack_pairs([extract_lease_pair(item) for item in messages])


def _encode_ack_single_body(msg_id: str, msg_lease: str) -> bytes:
    return json.dumps({"id": msg_id, "lease": msg_lease}, separators=(",", ":"), ensure_ascii=False).encode("utf-8")


def _unwrap_list_field(raw: Any, field: str) -> list[dict[str, Any]]:
    if isinstance(raw, dict):
        items = raw.get(field)
        if isinstance(items, list):
            return items
    raise TerraScaleError("parse", "parse_error", f'Expected a JSON object with a "{field}" array.')


def _validate_retry(delay_ms: int | None, error: str | None) -> dict[str, Any]:
    extra: dict[str, Any] = {}
    if delay_ms is not None:
        if isinstance(delay_ms, bool) or not isinstance(delay_ms, int) or delay_ms < 0:
            raise TerraScaleError("invalid", "validation_error", "delay_ms must be a non-negative integer.")
        extra["delayMs"] = delay_ms
    if error is not None:
        if not isinstance(error, str):
            raise TerraScaleError("invalid", "validation_error", "error must be a string.")
        extra["error"] = error
    return extra


def _validate_browse(state: str, limit: int | None, cursor: str | None) -> dict[str, str | None]:
    if state not in QUEUE_MESSAGE_STATES:
        raise TerraScaleError("invalid", "validation_error", "state must be one of ready, delayed, in_flight or dead.")
    check_int_range("limit", limit, 1, MAX_QUEUE_BROWSE_LIMIT)
    query: dict[str, str | None] = {"state": state}
    if limit is not None:
        query["limit"] = str(limit)
    if cursor:
        query["cursor"] = cursor
    return query


class QueueHandle:
    __slots__ = (
        "_transport",
        "name",
        "_scope",
        "_db_key",
        "_base_path",
        "_send_path",
        "_batch_path",
        "_receive_path",
        "_ack_path",
        "_ack_batch_path",
        "_retry_path",
        "_extend_path",
        "_messages_path",
        "_replay_path",
        "_purge_path",
    )

    def __init__(self, transport: SyncTransport, queues_path: str, name: str) -> None:
        validate_queue_name(name)
        self._transport = transport
        self.name = name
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
        raw = self._transport.json("GET", self._base_path, options=options)
        return QueueStats.from_dict(raw)

    def configure(
        self,
        *,
        max_attempts: int | None = None,
        visibility_seconds: int | None = None,
        options: RequestOptions | None = None,
    ) -> QueueStats:
        body = build_config_payload(max_attempts, visibility_seconds)
        raw = self._transport.json("PATCH", self._base_path, json_body=body, idempotent=True, options=options)
        return QueueStats.from_dict(raw)

    def delete(self, *, force: bool = False, options: RequestOptions | None = None) -> QueueDeletedResult:
        query = {"force": "true"} if force else None
        raw = self._transport.json("DELETE", self._base_path, query=query, idempotent=True, options=options)
        return QueueDeletedResult.from_dict(raw)

    def send(
        self,
        body: Any,
        *,
        delay_ms: int | None = None,
        deliver_at: str | datetime | None = None,
        deduplication_id: str | None = None,
        group: str | None = None,
        options: RequestOptions | None = None,
    ) -> QueueSent:
        payload = encode_send_payload_bytes(
            body,
            delay_ms=delay_ms,
            deliver_at=deliver_at,
            deduplication_id=deduplication_id,
            group=group,
        )
        raw = self._transport.fast_post(
            self._send_path,
            self._scope,
            self._db_key,
            payload,
            idempotent=deduplication_id is not None,
            options=options,
        )
        return QueueSent.from_dict(raw)

    def send_batch(
        self,
        messages: Sequence[QueueSendItem | Mapping[str, Any]],
        *,
        options: RequestOptions | None = None,
    ) -> list[QueueSent]:
        payload = _encode_batch_body(messages)
        idempotent = all(
            (item.deduplication_id is not None if isinstance(item, QueueSendItem) else item.get("deduplication_id", item.get("deduplicationId")) is not None)
            for item in messages
        )
        raw = self._transport.fast_post(
            self._batch_path,
            self._scope,
            self._db_key,
            payload,
            idempotent=idempotent,
            options=options,
        )
        return [QueueSent.from_dict(item) for item in _unwrap_list_field(raw, "messages")]

    def receive(
        self,
        *,
        limit: int | None = None,
        wait_ms: int | None = None,
        visibility_seconds: int | None = None,
        options: RequestOptions | None = None,
    ) -> list[QueueMessage]:
        body = build_receive_payload(limit, wait_ms, visibility_seconds)
        if visibility_seconds is None and limit is not None and wait_ms is not None:
            payload = f'{{"limit":{limit},"waitMs":{wait_ms}}}'.encode("ascii")
        else:
            payload = json.dumps(body, separators=(",", ":")).encode("utf-8") if body else b"{}"
        raw = self._transport.fast_post(
            self._receive_path,
            self._scope,
            self._db_key,
            payload,
            idempotent=False,
            options=_receive_options(wait_ms, options),
        )
        return [QueueMessage(self, item) for item in _unwrap_list_field(raw, "messages")]

    def ack(
        self,
        message: LeaseInput,
        lease: str | None = None,
        *,
        options: RequestOptions | None = None,
    ) -> QueueMutation:
        msg_id, msg_lease = extract_lease_pair(message, lease)
        raw = self._transport.fast_post(
            self._ack_path,
            self._scope,
            self._db_key,
            _encode_ack_single_body(msg_id, msg_lease),
            idempotent=False,
            options=options,
        )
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
        raw = self._transport.fast_post(
            self._ack_batch_path,
            self._scope,
            self._db_key,
            payload,
            idempotent=False,
            options=options,
        )
        return QueueAckBatchResult.from_dict(raw)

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
        raw = self._transport.json("POST", self._retry_path, json_body=body, idempotent=False, options=options)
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
        raw = self._transport.json("POST", self._extend_path, json_body=body, idempotent=False, options=options)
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
        raw = self._transport.json("GET", self._messages_path, query=query, options=options)
        return QueueMessagesPage.from_dict(raw)

    def get_message(self, message_id: str, *, options: RequestOptions | None = None) -> QueueMessageInfo:
        if not isinstance(message_id, str) or message_id == "":
            raise TerraScaleError("invalid", "validation_error", "Message id must not be empty.")
        raw = self._transport.json("GET", append_segment(self._messages_path, message_id), options=options)
        return QueueMessageInfo.from_dict(raw)

    def replay(
        self,
        *,
        id: str | None = None,
        ids: Sequence[str] | None = None,
        all: bool = False,
        options: RequestOptions | None = None,
    ) -> QueueReplayResult:
        body = build_replay_payload(id, ids, all)
        raw = self._transport.json("POST", self._replay_path, json_body=body, idempotent=False, options=options)
        return QueueReplayResult.from_dict(raw)

    def purge(self, state: str, *, options: RequestOptions | None = None) -> QueuePurgeResult:
        if state not in QUEUE_PURGE_STATES:
            raise TerraScaleError("invalid", "validation_error", "state must be one of ready, delayed or dead.")
        raw = self._transport.json("POST", self._purge_path, json_body={"state": state}, idempotent=False, options=options)
        return QueuePurgeResult.from_dict(raw)

    def consume(
        self,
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
        return consume_queue(
            self,
            handler,
            concurrency=concurrency,
            wait_ms=wait_ms,
            visibility_seconds=visibility_seconds,
            auto_extend=auto_extend,
            max_messages=max_messages,
            retry_delay_ms=retry_delay_ms,
            stop_event=stop_event,
            on_error=on_error,
            on_handler_error=on_handler_error,
        )


class AsyncQueueHandle:
    __slots__ = (
        "_transport",
        "name",
        "_scope",
        "_db_key",
        "_base_path",
        "_send_path",
        "_batch_path",
        "_receive_path",
        "_ack_path",
        "_ack_batch_path",
        "_retry_path",
        "_extend_path",
        "_messages_path",
        "_replay_path",
        "_purge_path",
    )

    def __init__(self, transport: AsyncTransport, queues_path: str, name: str) -> None:
        validate_queue_name(name)
        self._transport = transport
        self.name = name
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
        raw = await self._transport.json("GET", self._base_path, options=options)
        return QueueStats.from_dict(raw)

    async def configure(
        self,
        *,
        max_attempts: int | None = None,
        visibility_seconds: int | None = None,
        options: RequestOptions | None = None,
    ) -> QueueStats:
        body = build_config_payload(max_attempts, visibility_seconds)
        raw = await self._transport.json("PATCH", self._base_path, json_body=body, idempotent=True, options=options)
        return QueueStats.from_dict(raw)

    async def delete(self, *, force: bool = False, options: RequestOptions | None = None) -> QueueDeletedResult:
        query = {"force": "true"} if force else None
        raw = await self._transport.json("DELETE", self._base_path, query=query, idempotent=True, options=options)
        return QueueDeletedResult.from_dict(raw)

    async def send(
        self,
        body: Any,
        *,
        delay_ms: int | None = None,
        deliver_at: str | datetime | None = None,
        deduplication_id: str | None = None,
        group: str | None = None,
        options: RequestOptions | None = None,
    ) -> QueueSent:
        payload = encode_send_payload_bytes(
            body,
            delay_ms=delay_ms,
            deliver_at=deliver_at,
            deduplication_id=deduplication_id,
            group=group,
        )
        raw = await self._transport.fast_post(
            self._send_path,
            self._scope,
            self._db_key,
            payload,
            idempotent=deduplication_id is not None,
            options=options,
        )
        return QueueSent.from_dict(raw)

    async def send_batch(
        self,
        messages: Sequence[QueueSendItem | Mapping[str, Any]],
        *,
        options: RequestOptions | None = None,
    ) -> list[QueueSent]:
        payload = _encode_batch_body(messages)
        idempotent = all(
            (item.deduplication_id is not None if isinstance(item, QueueSendItem) else item.get("deduplication_id", item.get("deduplicationId")) is not None)
            for item in messages
        )
        raw = await self._transport.fast_post(
            self._batch_path,
            self._scope,
            self._db_key,
            payload,
            idempotent=idempotent,
            options=options,
        )
        return [QueueSent.from_dict(item) for item in _unwrap_list_field(raw, "messages")]

    async def receive(
        self,
        *,
        limit: int | None = None,
        wait_ms: int | None = None,
        visibility_seconds: int | None = None,
        options: RequestOptions | None = None,
    ) -> list[AsyncQueueMessage]:
        body = build_receive_payload(limit, wait_ms, visibility_seconds)
        payload = json.dumps(body, separators=(",", ":")).encode("utf-8") if body else b"{}"
        raw = await self._transport.fast_post(
            self._receive_path,
            self._scope,
            self._db_key,
            payload,
            idempotent=False,
            options=_receive_options(wait_ms, options),
        )
        return [AsyncQueueMessage(self, item) for item in _unwrap_list_field(raw, "messages")]

    async def ack(
        self,
        message: LeaseInput,
        lease: str | None = None,
        *,
        options: RequestOptions | None = None,
    ) -> QueueMutation:
        msg_id, msg_lease = extract_lease_pair(message, lease)
        raw = await self._transport.fast_post(
            self._ack_path,
            self._scope,
            self._db_key,
            _encode_ack_single_body(msg_id, msg_lease),
            idempotent=False,
            options=options,
        )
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
        raw = await self._transport.fast_post(
            self._ack_batch_path,
            self._scope,
            self._db_key,
            payload,
            idempotent=False,
            options=options,
        )
        return QueueAckBatchResult.from_dict(raw)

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
        raw = await self._transport.json("POST", self._retry_path, json_body=body, idempotent=False, options=options)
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
        raw = await self._transport.json("POST", self._extend_path, json_body=body, idempotent=False, options=options)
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
        raw = await self._transport.json("GET", self._messages_path, query=query, options=options)
        return QueueMessagesPage.from_dict(raw)

    async def get_message(self, message_id: str, *, options: RequestOptions | None = None) -> QueueMessageInfo:
        if not isinstance(message_id, str) or message_id == "":
            raise TerraScaleError("invalid", "validation_error", "Message id must not be empty.")
        raw = await self._transport.json("GET", append_segment(self._messages_path, message_id), options=options)
        return QueueMessageInfo.from_dict(raw)

    async def replay(
        self,
        *,
        id: str | None = None,
        ids: Sequence[str] | None = None,
        all: bool = False,
        options: RequestOptions | None = None,
    ) -> QueueReplayResult:
        body = build_replay_payload(id, ids, all)
        raw = await self._transport.json("POST", self._replay_path, json_body=body, idempotent=False, options=options)
        return QueueReplayResult.from_dict(raw)

    async def purge(self, state: str, *, options: RequestOptions | None = None) -> QueuePurgeResult:
        if state not in QUEUE_PURGE_STATES:
            raise TerraScaleError("invalid", "validation_error", "state must be one of ready, delayed or dead.")
        raw = await self._transport.json("POST", self._purge_path, json_body={"state": state}, idempotent=False, options=options)
        return QueuePurgeResult.from_dict(raw)

    async def consume(
        self,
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
        return await consume_queue_async(
            self,
            handler,
            concurrency=concurrency,
            wait_ms=wait_ms,
            visibility_seconds=visibility_seconds,
            auto_extend=auto_extend,
            max_messages=max_messages,
            retry_delay_ms=retry_delay_ms,
            stop_event=stop_event,
            on_error=on_error,
            on_handler_error=on_handler_error,
        )
