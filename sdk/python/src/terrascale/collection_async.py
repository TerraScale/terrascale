from __future__ import annotations

from collections.abc import Mapping, Sequence
from typing import Any

from .canonical import (
    check_aggregate_answer,
    to_aggregate_request,
    to_include_spec,
    try_count_get_params,
    try_query_get_params,
    try_search_get_params,
)
from .collection_helpers import (
    CollectionPaths,
    build_list_request,
    build_search_request,
    can_get_single,
    extract_count,
    format_expected_updated_at,
    joined,
    merge_unset_patch,
    normalize_field_def,
    normalize_relation_def,
    unwrap_items,
    validate_bulk_insert_docs,
    validate_document_payload,
    validate_get_many_ids,
)
from .errors import TerraScaleError
from .filter import COLLECTION_MODE_TO_WIRE, resolve_filter
from .live import LiveTarget
from .models import (
    AggregateResponse,
    BulkInsertResponse,
    BulkWriteResponse,
    CachedReadResult,
    CollectionDefinition,
    DeletedResponse,
    IndexInfo,
    QueryResponse,
    ReadCacheInfo,
    SearchHits,
    StoredDocument,
)
from .paths import validate_segment
from .query import AsyncQueryBuilder
from .transport import AsyncTransport, RequestOptions
from .vector_search import VectorSearchResponse, build_vector_search_request


class AsyncCollectionHandle:
    __slots__ = ("_transport", "_paths", "_live_target", "project_id", "database", "name")

    def __init__(self, transport: AsyncTransport, project_id: str | None, database: str, name: str) -> None:
        self._transport = transport
        self._paths = CollectionPaths(project_id, database, name)
        self._live_target = LiveTarget(self._paths.live_path, name)
        self.project_id = self._paths.project_id
        self.database = database
        self.name = name

    async def create(
        self,
        *,
        mode: str = "schemaless",
        fields: Sequence[Mapping[str, Any]] | None = None,
        indexes: Sequence[Mapping[str, Any]] | None = None,
        relations: Sequence[Mapping[str, Any]] | None = None,
        options: RequestOptions | None = None,
    ) -> CollectionDefinition:
        body: dict[str, Any] = {
            "name": self.name,
            "mode": COLLECTION_MODE_TO_WIRE.get(mode.lower(), mode),
        }
        if fields:
            body["fields"] = list(fields)
        if indexes:
            body["indexes"] = list(indexes)
        if relations:
            body["relations"] = list(relations)
        raw = await self._transport.json("POST", self._paths.collections_path, json_body=body, options=options)
        return CollectionDefinition.from_dict(raw)

    async def describe(self, options: RequestOptions | None = None) -> CollectionDefinition:
        raw = await self._transport.json("GET", self._paths.base_path, options=options)
        return CollectionDefinition.from_dict(raw)

    async def drop(self, options: RequestOptions | None = None) -> DeletedResponse:
        raw = await self._transport.json("DELETE", self._paths.base_path, idempotent=True, options=options)
        return DeletedResponse.from_dict(raw)

    async def add_field(self, name: str, spec: Mapping[str, Any], options: RequestOptions | None = None) -> CollectionDefinition:
        raw = await self._transport.json(
            "POST",
            self._paths.fields_path,
            json_body={"field": normalize_field_def(name, spec)},
            options=options,
        )
        return CollectionDefinition.from_dict(raw)

    async def drop_field(self, field: str, options: RequestOptions | None = None) -> CollectionDefinition:
        raw = await self._transport.json(
            "DELETE",
            f"{self._paths.fields_prefix}{validate_segment(field)}",
            idempotent=True,
            options=options,
        )
        return CollectionDefinition.from_dict(raw)

    async def add_relation(self, name: str, spec: Mapping[str, Any], options: RequestOptions | None = None) -> CollectionDefinition:
        raw = await self._transport.json(
            "POST",
            self._paths.relations_path,
            json_body={"relation": normalize_relation_def(name, spec)},
            options=options,
        )
        return CollectionDefinition.from_dict(raw)

    async def drop_relation(self, relation: str, options: RequestOptions | None = None) -> CollectionDefinition:
        raw = await self._transport.json(
            "DELETE",
            f"{self._paths.relations_prefix}{validate_segment(relation)}",
            idempotent=True,
            options=options,
        )
        return CollectionDefinition.from_dict(raw)

    async def list_indexes(self, options: RequestOptions | None = None) -> list[IndexInfo]:
        raw = await self._transport.json("GET", self._paths.indexes_path, options=options)
        return [IndexInfo.from_dict(item) for item in unwrap_items(raw)]

    async def create_index(
        self,
        name: str,
        fields: Sequence[str],
        *,
        unique: bool = False,
        options: RequestOptions | None = None,
    ) -> CollectionDefinition:
        raw = await self._transport.json(
            "POST",
            self._paths.indexes_path,
            json_body={"name": name, "fields": list(fields), "unique": unique},
            options=options,
        )
        return CollectionDefinition.from_dict(raw)

    async def drop_index(self, name: str, options: RequestOptions | None = None) -> DeletedResponse:
        raw = await self._transport.json(
            "DELETE",
            f"{self._paths.indexes_prefix}{validate_segment(name)}",
            idempotent=True,
            options=options,
        )
        return DeletedResponse.from_dict(raw)

    async def insert(self, data: Mapping[str, Any], options: RequestOptions | None = None) -> StoredDocument:
        payload = validate_document_payload(data, "Document")
        raw = await self._transport.json("POST", self._paths.documents_path, json_body=payload, options=options)
        return StoredDocument.from_dict(raw)

    async def get_with_cache(
        self,
        document_id: str,
        *,
        include: Sequence[str] | None = None,
        select: Sequence[str] | None = None,
        options: RequestOptions | None = None,
    ) -> CachedReadResult[StoredDocument]:
        inc = joined(include)
        sel = joined(select)
        query = None if (inc is None and sel is None) else {"include": inc, "select": sel}
        raw, cache_info = await self._transport.json_with_cache(
            "GET",
            f"{self._paths.documents_prefix}{validate_segment(document_id)}",
            query=query,
            options=options,
        )
        return CachedReadResult(StoredDocument.from_dict(raw), cache_info)

    async def get(
        self,
        document_id: str,
        *,
        include: Sequence[str] | None = None,
        select: Sequence[str] | None = None,
        options: RequestOptions | None = None,
    ) -> StoredDocument:
        return (await self.get_with_cache(document_id, include=include, select=select, options=options)).value

    async def get_many_with_cache(
        self,
        ids: Sequence[str],
        *,
        include: Sequence[str] | None = None,
        select: Sequence[str] | None = None,
        options: RequestOptions | None = None,
    ) -> CachedReadResult[list[StoredDocument | None]]:
        requested = validate_get_many_ids(ids)
        if not requested:
            return CachedReadResult([], ReadCacheInfo())
        keys = sorted(set(requested))
        if can_get_single(keys, include, select):
            try:
                single = await self.get_with_cache(keys[0], select=select, options=options)
            except TerraScaleError as error:
                if error.status != 404 or error.code != "document_not_found":
                    raise
                return CachedReadResult([None] * len(requested), ReadCacheInfo())
            return CachedReadResult([single.value] * len(requested), single.cache)
        req: dict[str, Any] = {
            "where": {"op": "In", "field": "id", "value": keys},
            "limit": len(keys),
            "includeTotal": False,
        }
        if include:
            req["include"] = [to_include_spec(item) for item in include]
        if select:
            req["select"] = list(select)
        result = await self.run_query_with_cache(req, options=options)
        by_id = {doc.id: doc for doc in result.value.items}
        ordered = [by_id.get(doc_id) for doc_id in requested]
        return CachedReadResult(ordered, result.cache)

    async def get_many(
        self,
        ids: Sequence[str],
        *,
        include: Sequence[str] | None = None,
        select: Sequence[str] | None = None,
        options: RequestOptions | None = None,
    ) -> list[StoredDocument | None]:
        return (await self.get_many_with_cache(ids, include=include, select=select, options=options)).value

    async def update(
        self,
        document_id: str,
        patch: Mapping[str, Any],
        *,
        unset: Sequence[str] | None = None,
        expected_updated_at: str | None = None,
        options: RequestOptions | None = None,
    ) -> StoredDocument:
        body = merge_unset_patch(patch, unset)
        expected = format_expected_updated_at(expected_updated_at)
        query = {"expectedUpdatedAt": expected} if expected is not None else None
        raw = await self._transport.json(
            "PATCH",
            f"{self._paths.documents_prefix}{validate_segment(document_id)}",
            query=query,
            json_body=body,
            options=options,
        )
        return StoredDocument.from_dict(raw)

    async def upsert(
        self,
        document_id: str,
        data: Mapping[str, Any],
        *,
        expected_updated_at: str | None = None,
        options: RequestOptions | None = None,
    ) -> StoredDocument:
        payload = validate_document_payload(data, "Document")
        expected = format_expected_updated_at(expected_updated_at)
        query = {"expectedUpdatedAt": expected} if expected is not None else None
        raw = await self._transport.json(
            "PUT",
            f"{self._paths.documents_prefix}{validate_segment(document_id)}",
            query=query,
            json_body=payload,
            idempotent=expected is None,
            options=options,
        )
        return StoredDocument.from_dict(raw)

    async def delete(
        self,
        document_id: str,
        *,
        expected_updated_at: str | None = None,
        options: RequestOptions | None = None,
    ) -> DeletedResponse:
        expected = format_expected_updated_at(expected_updated_at)
        query = {"expectedUpdatedAt": expected} if expected is not None else None
        raw = await self._transport.json(
            "DELETE",
            f"{self._paths.documents_prefix}{validate_segment(document_id)}",
            query=query,
            idempotent=expected is None,
            options=options,
        )
        return DeletedResponse.from_dict(raw)

    async def bulk_insert(
        self,
        documents: Sequence[Mapping[str, Any]],
        options: RequestOptions | None = None,
    ) -> BulkInsertResponse:
        validated = validate_bulk_insert_docs(documents)
        raw = await self._transport.json(
            "POST",
            self._paths.bulk_insert_path,
            json_body={"documents": validated},
            options=options,
        )
        return BulkInsertResponse.from_dict(raw)

    async def bulk_update(
        self,
        where: Mapping[str, Any],
        set_data: Mapping[str, Any],
        options: RequestOptions | None = None,
    ) -> BulkWriteResponse:
        payload = validate_document_payload(set_data, "Bulk update patch")
        raw = await self._transport.json(
            "POST",
            self._paths.bulk_update_path,
            json_body={"where": resolve_filter(where), "set": payload},
            options=options,
        )
        return BulkWriteResponse.from_dict(raw)

    async def bulk_delete(
        self,
        where: Mapping[str, Any],
        options: RequestOptions | None = None,
    ) -> BulkWriteResponse:
        raw = await self._transport.json(
            "POST",
            self._paths.bulk_delete_path,
            json_body={"where": resolve_filter(where)},
            options=options,
        )
        return BulkWriteResponse.from_dict(raw)

    def query(self) -> AsyncQueryBuilder:
        return AsyncQueryBuilder(
            lambda req, opts: self.run_query_with_cache(req, options=opts),
            live=(self._transport, self._live_target),
        )

    async def run_query_with_cache(
        self,
        request: Mapping[str, Any],
        options: RequestOptions | None = None,
    ) -> CachedReadResult[QueryResponse]:
        get_params = try_query_get_params(request)
        if get_params is not None:
            raw, cache_info = await self._transport.json_with_cache(
                "GET",
                self._paths.documents_path,
                query=get_params,
                options=options,
            )
            return CachedReadResult(QueryResponse.from_dict(raw), cache_info)
        raw, cache_info = await self._transport.json_with_cache(
            "POST",
            self._paths.query_path,
            json_body=dict(request),
            idempotent=True,
            options=options,
        )
        return CachedReadResult(QueryResponse.from_dict(raw), cache_info)

    async def run_query(self, request: Mapping[str, Any], options: RequestOptions | None = None) -> QueryResponse:
        return (await self.run_query_with_cache(request, options=options)).value

    async def list(
        self,
        *,
        where: Mapping[str, Any] | None = None,
        sort: str | Mapping[str, Any] | Sequence[str | Mapping[str, Any]] | None = None,
        include: Sequence[str | Mapping[str, Any]] | None = None,
        select: Sequence[str | Mapping[str, Any]] | None = None,
        limit: int | None = None,
        offset: int | None = None,
        cursor: str | None = None,
        include_total: bool | None = None,
        options: RequestOptions | None = None,
    ) -> QueryResponse:
        req = build_list_request(
            where=where,
            sort=sort,
            include=include,
            select=select,
            limit=limit,
            offset=offset,
            cursor=cursor,
            include_total=include_total,
        )
        return await self.run_query(req, options=options)

    async def count_with_cache(
        self,
        where: Mapping[str, Any] | None = None,
        options: RequestOptions | None = None,
    ) -> CachedReadResult[int]:
        resolved = None if where is None else resolve_filter(where)
        get_params = try_count_get_params(resolved)
        if get_params is not None:
            raw, cache_info = await self._transport.json_with_cache(
                "GET",
                self._paths.count_path,
                query=get_params if resolved is not None else None,
                options=options,
            )
            return CachedReadResult(extract_count(raw), cache_info)
        raw, cache_info = await self._transport.json_with_cache(
            "POST",
            self._paths.aggregate_path,
            json_body={"where": resolved},
            idempotent=True,
            options=options,
        )
        agg = AggregateResponse.from_dict(raw)
        row = agg.rows[0] if agg.rows else {"count": 0}
        return CachedReadResult(extract_count(row), cache_info)

    async def count(self, where: Mapping[str, Any] | None = None, options: RequestOptions | None = None) -> int:
        return (await self.count_with_cache(where, options=options)).value

    async def _send_search(self, request: dict[str, Any], options: RequestOptions | None) -> tuple[Any, ReadCacheInfo]:
        params = try_search_get_params(request)
        if params is not None:
            return await self._transport.json_with_cache("GET", self._paths.search_path, query=params, options=options)
        return await self._transport.json_with_cache("POST", self._paths.search_path, json_body=request, idempotent=True, options=options)

    async def search_with_cache(
        self,
        query: str,
        *,
        where: Mapping[str, Any] | None = None,
        include: Sequence[str | Mapping[str, Any]] | None = None,
        select: Sequence[str] | None = None,
        limit: int | None = None,
        offset: int | None = None,
        include_total: bool | None = None,
        options: RequestOptions | None = None,
        match: str | None = None,
        languages: Sequence[str] | None = None,
        scores: bool | None = None,
        vector: Mapping[str, Any] | None = None,
    ) -> CachedReadResult[QueryResponse]:
        request = build_search_request(
            query,
            where=where,
            include=include,
            select=select,
            limit=limit,
            offset=offset,
            include_total=include_total,
            match=match,
            languages=languages,
            scores=scores,
            vector=vector,
        )
        raw, cache_info = await self._send_search(request, options)
        return CachedReadResult(QueryResponse.from_dict(raw), cache_info)

    async def search(
        self,
        query: str,
        *,
        where: Mapping[str, Any] | None = None,
        include: Sequence[str | Mapping[str, Any]] | None = None,
        select: Sequence[str] | None = None,
        limit: int | None = None,
        offset: int | None = None,
        include_total: bool | None = None,
        options: RequestOptions | None = None,
        match: str | None = None,
        languages: Sequence[str] | None = None,
        scores: bool | None = None,
        vector: Mapping[str, Any] | None = None,
    ) -> QueryResponse:
        result = await self.search_with_cache(
            query,
            where=where,
            include=include,
            select=select,
            limit=limit,
            offset=offset,
            include_total=include_total,
            options=options,
            match=match,
            languages=languages,
            scores=scores,
            vector=vector,
        )
        return result.value

    async def search_ids_with_cache(
        self,
        query: str,
        *,
        where: Mapping[str, Any] | None = None,
        limit: int | None = None,
        offset: int | None = None,
        include_total: bool | None = None,
        options: RequestOptions | None = None,
        match: str | None = None,
        languages: Sequence[str] | None = None,
        vector: Mapping[str, Any] | None = None,
    ) -> CachedReadResult[SearchHits]:
        request = build_search_request(
            query,
            where=where,
            include=None,
            select=None,
            limit=limit,
            offset=offset,
            include_total=include_total,
            match=match,
            languages=languages,
            vector=vector,
            ids_only=True,
        )
        raw, cache_info = await self._send_search(request, options)
        return CachedReadResult(SearchHits.from_dict(raw), cache_info)

    async def search_ids(
        self,
        query: str,
        *,
        where: Mapping[str, Any] | None = None,
        limit: int | None = None,
        offset: int | None = None,
        include_total: bool | None = None,
        options: RequestOptions | None = None,
        match: str | None = None,
        languages: Sequence[str] | None = None,
        vector: Mapping[str, Any] | None = None,
    ) -> SearchHits:
        result = await self.search_ids_with_cache(
            query,
            where=where,
            limit=limit,
            offset=offset,
            include_total=include_total,
            options=options,
            match=match,
            languages=languages,
            vector=vector,
        )
        return result.value

    async def aggregate(
        self,
        *,
        where: Mapping[str, Any] | None = None,
        group_by: Sequence[str | Mapping[str, Any]] | None = None,
        metrics: Sequence[Mapping[str, Any]] | None = None,
        explain: bool = False,
        numbers: str | None = None,
        options: RequestOptions | None = None,
        having: Mapping[str, Any] | None = None,
        sort: str | Mapping[str, Any] | Sequence[str | Mapping[str, Any]] | None = None,
        limit: int | None = None,
        cursor: str | None = None,
    ) -> AggregateResponse:
        body = to_aggregate_request(
            where=where,
            group_by=group_by,
            metrics=metrics,
            explain=explain,
            numbers=numbers,
            having=having,
            sort=sort,
            limit=limit,
            cursor=cursor,
        )
        raw = await self._transport.json(
            "POST",
            self._paths.aggregate_path,
            json_body=body,
            idempotent=True,
            options=options,
        )
        return AggregateResponse.from_dict(check_aggregate_answer(body, raw))

    async def vector_search(
        self,
        field: str,
        vector: Sequence[float],
        *,
        where: Mapping[str, Any] | None = None,
        limit: int | None = None,
        options: RequestOptions | None = None,
    ) -> VectorSearchResponse:
        body = build_vector_search_request(field, vector, where=where, limit=limit)
        raw = await self._transport.json(
            "POST",
            self._paths.vector_search_path,
            json_body=body,
            idempotent=True,
            options=options,
        )
        return VectorSearchResponse.from_dict(raw)
