from __future__ import annotations

from collections.abc import Mapping, Sequence
from dataclasses import replace
from typing import TYPE_CHECKING, Any, Union

from .errors import TerraScaleError
from .queue_models import (
    MAX_QUEUE_ACK_BATCH,
    MAX_QUEUE_BATCH,
    MAX_QUEUE_BROWSE_LIMIT,
    QUEUE_MESSAGE_STATES,
    RECEIVE_TIMEOUT_MARGIN_SECONDS,
    QueueDelivery,
    QueueLeaseRef,
    QueueMutation,
    QueueSendItem,
    check_int_range,
    encode_ack_pairs_bytes,
    encode_ack_single_bytes,
    extract_lease_pair,
    extract_send_item,
)
from .transport import RequestOptions

if TYPE_CHECKING:
    from .queue import AsyncQueueHandle, QueueHandle

LeaseInput = Union[str, QueueLeaseRef, QueueDelivery, "QueueMessage", "AsyncQueueMessage", Mapping[str, Any], tuple[str, str]]


class QueueMessage:
    __slots__ = ("_queue", "attempt", "body", "enqueued_at", "expires_at", "group", "id", "lease", "tenant")

    def __init__(self, queue: QueueHandle, raw: Mapping[str, Any]) -> None:
        self._queue = queue
        self.id = raw["id"]
        self.body: Any = raw.get("body")
        self.attempt = raw.get("attempt", 0)
        self.enqueued_at = raw.get("enqueuedAt", "")
        self.lease = raw["lease"]
        self.expires_at = raw.get("expiresAt", "")
        self.group: str | None = raw.get("group") or None
        self.tenant: str | None = raw.get("tenant") or None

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
            tenant=self.tenant,
        )

    def __repr__(self) -> str:
        return f"QueueMessage(id={self.id!r}, attempt={self.attempt!r}, group={self.group!r})"


class AsyncQueueMessage:
    __slots__ = ("_queue", "attempt", "body", "enqueued_at", "expires_at", "group", "id", "lease", "tenant")

    def __init__(self, queue: AsyncQueueHandle, raw: Mapping[str, Any]) -> None:
        self._queue = queue
        self.id = raw["id"]
        self.body: Any = raw.get("body")
        self.attempt = raw.get("attempt", 0)
        self.enqueued_at = raw.get("enqueuedAt", "")
        self.lease = raw["lease"]
        self.expires_at = raw.get("expiresAt", "")
        self.group: str | None = raw.get("group") or None
        self.tenant: str | None = raw.get("tenant") or None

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
            tenant=self.tenant,
        )

    def __repr__(self) -> str:
        return f"AsyncQueueMessage(id={self.id!r}, attempt={self.attempt!r}, group={self.group!r})"


def receive_options(wait_ms: int | None, options: RequestOptions | None) -> RequestOptions | None:
    if not wait_ms or wait_ms <= 0:
        return options
    if options is not None and options.timeout is not None:
        return options
    timeout = (wait_ms / 1000.0) + RECEIVE_TIMEOUT_MARGIN_SECONDS
    if options is None:
        return RequestOptions(timeout=timeout)
    return replace(options, timeout=timeout)


def encode_batch_body(messages: Sequence[QueueSendItem | Mapping[str, Any]]) -> bytes:
    count = len(messages)
    if count == 0 or count > MAX_QUEUE_BATCH:
        raise TerraScaleError("invalid", "validation_error", f"A queue batch holds 1 to {MAX_QUEUE_BATCH} messages.")
    parts = [extract_send_item(item) for item in messages]
    return b'{"messages":[' + b",".join(parts) + b"]}"


def encode_ack_pairs(pairs: Sequence[tuple[str, str]]) -> bytes:
    return encode_ack_pairs_bytes(pairs)


def encode_ack_batch_body(messages: Sequence[LeaseInput]) -> bytes:
    count = len(messages)
    if count == 0 or count > MAX_QUEUE_ACK_BATCH:
        raise TerraScaleError("invalid", "validation_error", f"An ack batch holds 1 to {MAX_QUEUE_ACK_BATCH} messages.")
    return encode_ack_pairs_bytes([extract_lease_pair(item) for item in messages])


def encode_ack_single_body(msg_id: str, msg_lease: str) -> bytes:
    return encode_ack_single_bytes(msg_id, msg_lease)


def can_auto_batch(options: RequestOptions | None) -> bool:
    return options is None or (options.timeout is None and options.max_attempts is None and not options.headers)


def can_retry_send(item: QueueSendItem | Mapping[str, Any]) -> bool:
    if isinstance(item, QueueSendItem):
        return item.deduplication_id is not None and item.on_duplicate != "replace"
    if item.get("deduplication_id") is None and item.get("deduplicationId") is None:
        return False
    action = item.get("on_duplicate")
    return (action if action is not None else item.get("onDuplicate")) != "replace"


def unwrap_list_field(raw: Any, field: str) -> list[dict[str, Any]]:
    if isinstance(raw, dict):
        items = raw.get(field)
        if isinstance(items, list):
            return items
    raise TerraScaleError("parse", "parse_error", f'Expected a JSON object with a "{field}" array.')


def validate_retry(delay_ms: int | None, error: str | None) -> dict[str, Any]:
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


def validate_browse(state: str, limit: int | None, cursor: str | None) -> dict[str, str | None]:
    if state not in QUEUE_MESSAGE_STATES:
        raise TerraScaleError("invalid", "validation_error", "state must be one of ready, delayed, in_flight or dead.")
    check_int_range("limit", limit, 1, MAX_QUEUE_BROWSE_LIMIT)
    query: dict[str, str | None] = {"state": state}
    if limit is not None:
        query["limit"] = str(limit)
    if cursor:
        query["cursor"] = cursor
    return query
