from __future__ import annotations

from collections.abc import Mapping, Sequence
from dataclasses import dataclass
from datetime import datetime
from typing import Any

from .cache import bookmark_scope, database_route_key
from .errors import TerraScaleError
from .paths import append_segment, append_static
from .queue_messages import unwrap_list_field
from .queue_models import (
    MAX_TOPIC_BATCH,
    QueueSendItem,
    QueueStats,
    encode_send_payload_bytes,
    extract_send_item,
    validate_queue_name,
)
from .transport import AsyncTransport, RequestOptions, SyncTransport

__all__ = ["AsyncTopicHandle", "QueueTopic", "TopicDelivery", "TopicHandle"]


@dataclass(frozen=True, slots=True)
class TopicDelivery:
    queue: str
    id: str
    duplicate: bool


@dataclass(frozen=True, slots=True)
class QueueTopic:
    topic: str
    queues: dict[str, Any]

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueTopic:
        return cls(topic=str(raw["topic"]), queues={str(item["queue"]): item.get("filter") for item in raw.get("queues") or ()})


def _topic_name(name: str) -> str:
    try:
        return validate_queue_name(name)
    except TerraScaleError as exc:
        raise TerraScaleError("invalid", exc.code, exc.message.replace("queue name", "topic name")) from None


def _deliveries(raw: Any) -> list[TopicDelivery]:
    return [TopicDelivery(str(item["queue"]), str(item["id"]), item.get("duplicate") is True) for item in unwrap_list_field(raw, "queues")]


def _batch(messages: Sequence[QueueSendItem | Mapping[str, Any]]) -> bytes:
    if not 0 < len(messages) <= MAX_TOPIC_BATCH:
        raise TerraScaleError("invalid", "validation_error", f"A topic batch holds 1 to {MAX_TOPIC_BATCH} messages.")
    return b'{"messages":[' + b",".join(extract_send_item(item) for item in messages) + b"]}"


class TopicHandle:
    __slots__ = ("_db_key", "_path", "_scope", "_transport", "name")

    def __init__(self, transport: SyncTransport, topics_path: str, name: str) -> None:
        self._transport = transport
        self.name = _topic_name(name)
        self._path = append_segment(topics_path, name)
        self._scope = bookmark_scope(self._path)
        self._db_key = database_route_key(self._path) or ""

    def get(self, *, options: RequestOptions | None = None) -> QueueTopic:
        return QueueTopic.from_dict(self._transport.json("GET", self._path, options=options))

    def publish(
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
    ) -> list[TopicDelivery]:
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
        again = deduplication_id is not None and on_duplicate != "replace"
        return _deliveries(self._transport.fast_post(append_static(self._path, "/publish"), self._scope, self._db_key, payload, idempotent=again, options=options))

    def publish_batch(self, messages: Sequence[QueueSendItem | Mapping[str, Any]], *, options: RequestOptions | None = None) -> list[list[TopicDelivery]]:
        raw = self._transport.fast_post(append_static(self._path, "/batch"), self._scope, self._db_key, _batch(messages), idempotent=False, options=options)
        return [_deliveries(item) for item in unwrap_list_field(raw, "messages")]

    def subscribe(self, queue: str, *, filter: Mapping[str, Any] | None = None, options: RequestOptions | None = None) -> QueueStats:
        body = {} if filter is None else {"filter": dict(filter)}
        return QueueStats.from_dict(self._transport.json("PUT", self._queue_path(queue), json_body=body, idempotent=True, options=options))

    def unsubscribe(self, queue: str, *, options: RequestOptions | None = None) -> QueueStats:
        return QueueStats.from_dict(self._transport.json("DELETE", self._queue_path(queue), options=options))

    def _queue_path(self, queue: str) -> str:
        return append_segment(append_static(self._path, "/queues"), validate_queue_name(queue))


class AsyncTopicHandle:
    __slots__ = ("_db_key", "_path", "_scope", "_transport", "name")

    def __init__(self, transport: AsyncTransport, topics_path: str, name: str) -> None:
        self._transport = transport
        self.name = _topic_name(name)
        self._path = append_segment(topics_path, name)
        self._scope = bookmark_scope(self._path)
        self._db_key = database_route_key(self._path) or ""

    async def get(self, *, options: RequestOptions | None = None) -> QueueTopic:
        return QueueTopic.from_dict(await self._transport.json("GET", self._path, options=options))

    async def publish(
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
    ) -> list[TopicDelivery]:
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
        again = deduplication_id is not None and on_duplicate != "replace"
        return _deliveries(await self._transport.fast_post(append_static(self._path, "/publish"), self._scope, self._db_key, payload, idempotent=again, options=options))

    async def publish_batch(self, messages: Sequence[QueueSendItem | Mapping[str, Any]], *, options: RequestOptions | None = None) -> list[list[TopicDelivery]]:
        raw = await self._transport.fast_post(append_static(self._path, "/batch"), self._scope, self._db_key, _batch(messages), idempotent=False, options=options)
        return [_deliveries(item) for item in unwrap_list_field(raw, "messages")]

    async def subscribe(self, queue: str, *, filter: Mapping[str, Any] | None = None, options: RequestOptions | None = None) -> QueueStats:
        body = {} if filter is None else {"filter": dict(filter)}
        return QueueStats.from_dict(await self._transport.json("PUT", self._queue_path(queue), json_body=body, idempotent=True, options=options))

    async def unsubscribe(self, queue: str, *, options: RequestOptions | None = None) -> QueueStats:
        return QueueStats.from_dict(await self._transport.json("DELETE", self._queue_path(queue), options=options))

    def _queue_path(self, queue: str) -> str:
        return append_segment(append_static(self._path, "/queues"), validate_queue_name(queue))
