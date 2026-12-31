from __future__ import annotations

from collections.abc import Awaitable, Callable, Mapping, Sequence
from datetime import datetime
from typing import Any

from .collection import (
    AsyncCollectionHandle,
    CollectionHandle,
    merge_unset_patch,
    validate_document_payload,
)
from .collection_helpers import format_expected_updated_at
from .errors import TerraScaleError
from .filter import TRANSACTION_OP_TO_WIRE
from .models import TransactionResponse
from .queue import AsyncQueueHandle, QueueHandle
from .queue_models import build_send_payload, validate_queue_name
from .topic import AsyncTopicHandle, TopicHandle
from .transport import RequestOptions


def _collection_name(target: str | CollectionHandle | AsyncCollectionHandle) -> str:
    return target if isinstance(target, str) else target.name


def _queue_name(target: str | QueueHandle | AsyncQueueHandle) -> str:
    name = target if isinstance(target, str) else target.name
    return validate_queue_name(name)


class _BaseTransactionBuilder:
    def __init__(self) -> None:
        self._operations: list[dict[str, Any]] = []

    @property
    def size(self) -> int:
        return len(self._operations)

    @property
    def operations(self) -> list[dict[str, Any]]:
        return list(self._operations)

    def create(
        self,
        collection: str | CollectionHandle | AsyncCollectionHandle,
        data: Mapping[str, Any],
        *,
        document_id: str | None = None,
    ) -> Any:
        payload = validate_document_payload(data, "Transaction document")
        return self._push("create", collection, document_id, payload)

    def update(
        self,
        collection: str | CollectionHandle | AsyncCollectionHandle,
        document_id: str,
        data: Mapping[str, Any],
        *,
        unset: Sequence[str] | None = None,
        if_updated_at: str | None = None,
    ) -> Any:
        payload = merge_unset_patch(data, unset)
        return self._push("update", collection, document_id, payload, if_updated_at)

    def upsert(
        self,
        collection: str | CollectionHandle | AsyncCollectionHandle,
        document_id: str,
        data: Mapping[str, Any],
        *,
        if_updated_at: str | None = None,
    ) -> Any:
        payload = validate_document_payload(data, "Transaction document")
        return self._push("upsert", collection, document_id, payload, if_updated_at)

    def delete(
        self,
        collection: str | CollectionHandle | AsyncCollectionHandle,
        document_id: str,
        *,
        if_updated_at: str | None = None,
        if_exists: bool = False,
    ) -> Any:
        return self._push("delete", collection, document_id, None, if_updated_at, if_exists)

    def check(
        self,
        collection: str | CollectionHandle | AsyncCollectionHandle,
        document_id: str,
        if_updated_at: str,
    ) -> Any:
        if not document_id or not if_updated_at:
            raise TerraScaleError("invalid", "validation_error", "Check requires document_id and if_updated_at.")
        return self._push("check", collection, document_id, None, if_updated_at)

    def enqueue(
        self,
        queue: str | QueueHandle | AsyncQueueHandle,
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
    ) -> Any:
        name = _queue_name(queue)
        payload = build_send_payload(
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
        return self._push("enqueue", name, None, payload)

    def publish(
        self,
        topic: str | TopicHandle | AsyncTopicHandle,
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
    ) -> Any:
        name = validate_queue_name(topic) if isinstance(topic, str) else topic.name
        payload = build_send_payload(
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
        return self._push("publish", name, None, payload)

    def ack(
        self,
        queue: str | QueueHandle | AsyncQueueHandle,
        message_id: str,
        lease: str,
    ) -> Any:
        name = _queue_name(queue)
        if not message_id or not lease:
            raise ValueError("Ack requires message_id and lease.")
        return self._push("ack", name, message_id, {"lease": lease})

    def to_request(self, *, return_documents: bool | None = None) -> dict[str, Any]:
        request: dict[str, Any] = {"operations": list(self._operations)}
        if return_documents is not None:
            request["returnDocuments"] = return_documents
        return request

    def _push(
        self,
        op: str,
        collection: str | CollectionHandle | AsyncCollectionHandle,
        document_id: str | None,
        data: dict[str, Any] | None,
        if_updated_at: str | None = None,
        if_exists: bool = False,
    ) -> Any:
        name = collection if type(collection) is str else _collection_name(collection)
        entry: dict[str, Any] = {"op": TRANSACTION_OP_TO_WIRE[op], "collection": name}
        if document_id is not None:
            entry["id"] = document_id
        if data is not None:
            entry["data"] = data
        if if_exists:
            entry["ifExists"] = True
        if if_updated_at is not None:
            entry["ifUpdatedAt"] = format_expected_updated_at(if_updated_at, "if_updated_at")
        self._operations.append(entry)
        return self


class TransactionBuilder(_BaseTransactionBuilder):
    def __init__(self, executor: Callable[[dict[str, Any], RequestOptions | None], TransactionResponse]) -> None:
        super().__init__()
        self._executor = executor

    def commit(self, options: RequestOptions | None = None, *, return_documents: bool | None = None) -> TransactionResponse:
        return self._executor(self.to_request(return_documents=return_documents), options)


class AsyncTransactionBuilder(_BaseTransactionBuilder):
    def __init__(self, executor: Callable[[dict[str, Any], RequestOptions | None], Awaitable[TransactionResponse]]) -> None:
        super().__init__()
        self._executor = executor

    async def commit(self, options: RequestOptions | None = None, *, return_documents: bool | None = None) -> TransactionResponse:
        return await self._executor(self.to_request(return_documents=return_documents), options)
