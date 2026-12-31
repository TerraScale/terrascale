from __future__ import annotations

from collections.abc import AsyncIterator, Iterator, Mapping, Sequence
from typing import Any

from .channels import ChannelSocket, ChannelSocketOptions
from .channels_async import AsyncChannelSocket
from .collection import AsyncCollectionHandle, CollectionHandle
from .errors import TerraScaleError
from .filter import COLLECTION_MODE_TO_WIRE
from .models import (
    CollectionDefinition,
    DatabaseDetails,
    DeletedResponse,
    IndexInfo,
    TransactionResponse,
)
from .paths import append_segment, append_static, scoped_path
from .queue import AsyncQueueHandle, QueueHandle
from .queue_messages import unwrap_list_field
from .queue_models import (
    MAX_QUEUE_LIST_LIMIT,
    QueueImportResult,
    QueueListPage,
    check_int_range,
)
from .topic import AsyncTopicHandle, QueueTopic, TopicHandle
from .transaction import AsyncTransactionBuilder, TransactionBuilder
from .transport import AsyncTransport, RequestOptions, SyncTransport


def _queue_list_query(limit: int | None, cursor: str | None) -> dict[str, str | None] | None:
    check_int_range("limit", limit, 1, MAX_QUEUE_LIST_LIMIT)
    if limit is None and not cursor:
        return None
    return {
        "limit": str(limit) if limit is not None else None,
        "cursor": cursor if cursor else None,
    }


def _unwrap_items(raw: Any) -> list[dict[str, Any]]:
    if isinstance(raw, dict) and isinstance(raw.get("items"), list):
        return [item for item in raw["items"] if isinstance(item, dict)]
    raise TerraScaleError("parse", "parse_error", 'Expected a JSON object with an "items" array.')


def _create_collection_body(
    name: str,
    mode: str,
    fields: Sequence[Mapping[str, Any]] | None,
    indexes: Sequence[Mapping[str, Any]] | None,
    relations: Sequence[Mapping[str, Any]] | None,
) -> dict[str, Any]:
    body: dict[str, Any] = {
        "name": name,
        "mode": COLLECTION_MODE_TO_WIRE.get(mode.lower(), mode),
    }
    if fields:
        body["fields"] = list(fields)
    if indexes:
        body["indexes"] = list(indexes)
    if relations:
        body["relations"] = list(relations)
    return body


class DatabaseClient:
    def __init__(self, transport: SyncTransport, project_id: str | None, name: str) -> None:
        self._transport = transport
        self.project_id = project_id or ""
        self.name = name
        self._base_path = scoped_path(self.project_id or None, "databases", name)
        self._collections_path = append_static(self._base_path, "/collections")
        self._queues_path = append_static(self._base_path, "/queues")
        self._topics_path = append_static(self._base_path, "/topics")
        self._transactions_path = append_static(self._base_path, "/transactions")

    @property
    def project_inferred(self) -> bool:
        return self.project_id == ""

    def collection(self, name: str) -> CollectionHandle:
        return CollectionHandle(self._transport, self.project_id or None, self.name, name)

    def queue(self, name: str, *, auto_batch: bool | None = None) -> QueueHandle:
        return QueueHandle(self._transport, self._queues_path, name, auto_batch=auto_batch)

    def topic(self, name: str) -> TopicHandle:
        return TopicHandle(self._transport, self._topics_path, name)

    def list_topics(self, *, options: RequestOptions | None = None) -> list[QueueTopic]:
        raw = self._transport.json("GET", self._topics_path, options=options)
        return [QueueTopic.from_dict(item) for item in unwrap_list_field(raw, "topics")]

    def connect_channels(self, options: ChannelSocketOptions | None = None) -> ChannelSocket:
        return ChannelSocket(self._transport, append_static(self._base_path, "/channels/socket"), options)

    def export_queues(self, *, options: RequestOptions | None = None) -> Iterator[bytes]:
        path = append_static(self._base_path, "/export/queues")
        with self._transport.stream(path, json_body=None, options=options, export=True) as response:
            yield from response.iter_bytes()

    def import_queues(self, ndjson: bytes, *, options: RequestOptions | None = None) -> QueueImportResult:
        path = append_static(self._queues_path, "/import")
        raw = self._transport.json("POST", path, body_bytes=ndjson, idempotent=False, options=options)
        return QueueImportResult.from_dict(raw)

    def list_queues(
        self,
        *,
        limit: int | None = None,
        cursor: str | None = None,
        options: RequestOptions | None = None,
    ) -> QueueListPage:
        raw = self._transport.json("GET", self._queues_path, query=_queue_list_query(limit, cursor), options=options)
        return QueueListPage.from_dict(raw)

    def get(self, options: RequestOptions | None = None) -> DatabaseDetails:
        raw = self._transport.json("GET", self._base_path, options=options)
        return DatabaseDetails.from_dict(raw)

    def list_collections(self, options: RequestOptions | None = None) -> list[CollectionDefinition]:
        raw = self._transport.json("GET", self._collections_path, options=options)
        return [CollectionDefinition.from_dict(item) for item in _unwrap_items(raw)]

    def create_collection(
        self,
        name: str,
        *,
        mode: str = "schemaless",
        fields: Sequence[Mapping[str, Any]] | None = None,
        indexes: Sequence[Mapping[str, Any]] | None = None,
        relations: Sequence[Mapping[str, Any]] | None = None,
        options: RequestOptions | None = None,
    ) -> CollectionDefinition:
        body = _create_collection_body(name, mode, fields, indexes, relations)
        raw = self._transport.json("POST", self._collections_path, json_body=body, options=options)
        return CollectionDefinition.from_dict(raw)

    def get_collection(self, name: str, options: RequestOptions | None = None) -> CollectionDefinition:
        raw = self._transport.json("GET", append_segment(self._collections_path, name), options=options)
        return CollectionDefinition.from_dict(raw)

    def drop_collection(self, name: str, options: RequestOptions | None = None) -> DeletedResponse:
        raw = self._transport.json("DELETE", append_segment(self._collections_path, name), idempotent=True, options=options)
        return DeletedResponse.from_dict(raw)

    def list_indexes(self, collection: str, options: RequestOptions | None = None) -> list[IndexInfo]:
        return self.collection(collection).list_indexes(options=options)

    def create_index(
        self,
        collection: str,
        name: str,
        fields: Sequence[str],
        *,
        unique: bool = False,
        options: RequestOptions | None = None,
    ) -> CollectionDefinition:
        return self.collection(collection).create_index(name, fields, unique=unique, options=options)

    def drop_index(self, collection: str, name: str, options: RequestOptions | None = None) -> DeletedResponse:
        return self.collection(collection).drop_index(name, options=options)

    def begin_transaction(self) -> TransactionBuilder:
        return TransactionBuilder(lambda req, opts: self.run_transaction(req, options=opts))

    def run_transaction(self, request: Mapping[str, Any], options: RequestOptions | None = None) -> TransactionResponse:
        raw = self._transport.json("POST", self._transactions_path, json_body=dict(request), options=options)
        return TransactionResponse.from_dict(raw)


class AsyncDatabaseClient:
    def __init__(self, transport: AsyncTransport, project_id: str | None, name: str) -> None:
        self._transport = transport
        self.project_id = project_id or ""
        self.name = name
        self._base_path = scoped_path(self.project_id or None, "databases", name)
        self._collections_path = append_static(self._base_path, "/collections")
        self._queues_path = append_static(self._base_path, "/queues")
        self._topics_path = append_static(self._base_path, "/topics")
        self._transactions_path = append_static(self._base_path, "/transactions")

    @property
    def project_inferred(self) -> bool:
        return self.project_id == ""

    def collection(self, name: str) -> AsyncCollectionHandle:
        return AsyncCollectionHandle(self._transport, self.project_id or None, self.name, name)

    def queue(self, name: str, *, auto_batch: bool | None = None) -> AsyncQueueHandle:
        return AsyncQueueHandle(self._transport, self._queues_path, name, auto_batch=auto_batch)

    def topic(self, name: str) -> AsyncTopicHandle:
        return AsyncTopicHandle(self._transport, self._topics_path, name)

    async def list_topics(self, *, options: RequestOptions | None = None) -> list[QueueTopic]:
        raw = await self._transport.json("GET", self._topics_path, options=options)
        return [QueueTopic.from_dict(item) for item in unwrap_list_field(raw, "topics")]

    async def connect_channels(self, options: ChannelSocketOptions | None = None) -> AsyncChannelSocket:
        return await AsyncChannelSocket.connect(self._transport, append_static(self._base_path, "/channels/socket"), options)

    async def export_queues(self, *, options: RequestOptions | None = None) -> AsyncIterator[bytes]:
        path = append_static(self._base_path, "/export/queues")
        async with self._transport.stream(path, json_body=None, options=options, export=True) as response:
            async for chunk in response.aiter_bytes():
                yield chunk

    async def import_queues(self, ndjson: bytes, *, options: RequestOptions | None = None) -> QueueImportResult:
        path = append_static(self._queues_path, "/import")
        raw = await self._transport.json("POST", path, body_bytes=ndjson, idempotent=False, options=options)
        return QueueImportResult.from_dict(raw)

    async def list_queues(
        self,
        *,
        limit: int | None = None,
        cursor: str | None = None,
        options: RequestOptions | None = None,
    ) -> QueueListPage:
        raw = await self._transport.json("GET", self._queues_path, query=_queue_list_query(limit, cursor), options=options)
        return QueueListPage.from_dict(raw)

    async def get(self, options: RequestOptions | None = None) -> DatabaseDetails:
        raw = await self._transport.json("GET", self._base_path, options=options)
        return DatabaseDetails.from_dict(raw)

    async def list_collections(self, options: RequestOptions | None = None) -> list[CollectionDefinition]:
        raw = await self._transport.json("GET", self._collections_path, options=options)
        return [CollectionDefinition.from_dict(item) for item in _unwrap_items(raw)]

    async def create_collection(
        self,
        name: str,
        *,
        mode: str = "schemaless",
        fields: Sequence[Mapping[str, Any]] | None = None,
        indexes: Sequence[Mapping[str, Any]] | None = None,
        relations: Sequence[Mapping[str, Any]] | None = None,
        options: RequestOptions | None = None,
    ) -> CollectionDefinition:
        body = _create_collection_body(name, mode, fields, indexes, relations)
        raw = await self._transport.json("POST", self._collections_path, json_body=body, options=options)
        return CollectionDefinition.from_dict(raw)

    async def get_collection(self, name: str, options: RequestOptions | None = None) -> CollectionDefinition:
        raw = await self._transport.json("GET", append_segment(self._collections_path, name), options=options)
        return CollectionDefinition.from_dict(raw)

    async def drop_collection(self, name: str, options: RequestOptions | None = None) -> DeletedResponse:
        raw = await self._transport.json("DELETE", append_segment(self._collections_path, name), idempotent=True, options=options)
        return DeletedResponse.from_dict(raw)

    async def list_indexes(self, collection: str, options: RequestOptions | None = None) -> list[IndexInfo]:
        return await self.collection(collection).list_indexes(options=options)

    async def create_index(
        self,
        collection: str,
        name: str,
        fields: Sequence[str],
        *,
        unique: bool = False,
        options: RequestOptions | None = None,
    ) -> CollectionDefinition:
        return await self.collection(collection).create_index(name, fields, unique=unique, options=options)

    async def drop_index(self, collection: str, name: str, options: RequestOptions | None = None) -> DeletedResponse:
        return await self.collection(collection).drop_index(name, options=options)

    def begin_transaction(self) -> AsyncTransactionBuilder:
        return AsyncTransactionBuilder(lambda req, opts: self.run_transaction(req, options=opts))

    async def run_transaction(self, request: Mapping[str, Any], options: RequestOptions | None = None) -> TransactionResponse:
        raw = await self._transport.json("POST", self._transactions_path, json_body=dict(request), options=options)
        return TransactionResponse.from_dict(raw)
