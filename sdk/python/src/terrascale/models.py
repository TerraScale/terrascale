from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any, Generic, TypeVar

T = TypeVar("T")


@dataclass(frozen=True, slots=True)
class ReadCacheInfo:
    etag: str | None = None
    cache_control: str | None = None
    cdn_cache_control: str | None = None
    cache_tag: str | None = None
    not_modified: bool = False
    used_read_token: bool = False
    from_cache: bool = False
    request_id: str | None = None

    def to_dict(self) -> dict[str, Any]:
        return {
            "etag": self.etag,
            "cacheControl": self.cache_control,
            "cdnCacheControl": self.cdn_cache_control,
            "cacheTag": self.cache_tag,
            "notModified": self.not_modified,
            "usedReadToken": self.used_read_token,
            "fromCache": self.from_cache,
            "requestId": self.request_id,
        }


@dataclass(frozen=True, slots=True)
class CachedReadResult(Generic[T]):
    value: T
    cache: ReadCacheInfo


@dataclass(frozen=True, slots=True)
class HealthResponse:
    status: str
    region: str = ""
    node: str = ""

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> HealthResponse:
        return cls(
            status=str(raw.get("status", "")),
            region=str(raw.get("region", "")),
            node=str(raw.get("node", "")),
        )

    def to_dict(self) -> dict[str, Any]:
        return {"status": self.status, "region": self.region, "node": self.node}


@dataclass(frozen=True, slots=True)
class StoredDocument:
    id: str
    created_at: str
    updated_at: str
    data: dict[str, Any]
    score: float | None = None

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> StoredDocument:
        return _read_document(cls, raw)

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {
            "id": self.id,
            "createdAt": self.created_at,
            "updatedAt": self.updated_at,
            "data": self.data,
        }
        if self.score is not None:
            out["score"] = self.score
        return out


_document_slots: Any = StoredDocument
_set_document_id = _document_slots.id.__set__
_set_document_created_at = _document_slots.created_at.__set__
_set_document_updated_at = _document_slots.updated_at.__set__
_set_document_data = _document_slots.data.__set__
_set_document_score = _document_slots.score.__set__


def _read_document(cls: type[StoredDocument], raw: dict[str, Any]) -> StoredDocument:
    get = raw.get
    doc_id = get("id", "")
    created_at = get("createdAt", "")
    updated_at = get("updatedAt", "")
    payload = get("data")
    score = get("score")
    document = object.__new__(cls)
    _set_document_id(document, doc_id if type(doc_id) is str else str(doc_id))
    _set_document_created_at(document, created_at if type(created_at) is str else str(created_at))
    _set_document_updated_at(document, updated_at if type(updated_at) is str else str(updated_at))
    _set_document_data(document, payload.copy() if type(payload) is dict else (dict(payload) if isinstance(payload, dict) else {}))
    _set_document_score(document, None if score is None else float(score))
    return document


@dataclass(frozen=True, slots=True)
class QueryResponse:
    items: list[StoredDocument]
    total: int
    limit: int
    offset: int
    next_cursor: str | None = None

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> QueryResponse:
        raw_items = raw.get("items")
        items = [_read_document(StoredDocument, item) for item in raw_items if isinstance(item, dict)] if isinstance(raw_items, list) else []
        cursor = raw.get("nextCursor")
        total = raw.get("total", 0)
        limit = raw.get("limit", 0)
        offset = raw.get("offset", 0)
        return cls(
            items,
            total if type(total) is int else int(total),
            limit if type(limit) is int else int(limit),
            offset if type(offset) is int else int(offset),
            cursor if type(cursor) is str and cursor else (cursor if isinstance(cursor, str) and cursor else None),
        )

    def to_dict(self) -> dict[str, Any]:
        result: dict[str, Any] = {
            "items": [item.to_dict() for item in self.items],
            "total": self.total,
            "limit": self.limit,
            "offset": self.offset,
        }
        if self.next_cursor is not None:
            result["nextCursor"] = self.next_cursor
        return result


@dataclass(frozen=True, slots=True)
class SearchHit:
    id: str
    score: float

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> SearchHit:
        return cls(id=str(raw.get("id", "")), score=float(raw.get("score", 0.0)))

    def to_dict(self) -> dict[str, Any]:
        return {"id": self.id, "score": self.score}


@dataclass(frozen=True, slots=True)
class SearchHits:
    items: list[SearchHit]
    total: int
    limit: int
    offset: int

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> SearchHits:
        raw_items = raw.get("items")
        return cls(
            items=[SearchHit.from_dict(item) for item in raw_items if isinstance(item, dict)] if isinstance(raw_items, list) else [],
            total=int(raw.get("total", 0)),
            limit=int(raw.get("limit", 0)),
            offset=int(raw.get("offset", 0)),
        )

    def to_dict(self) -> dict[str, Any]:
        return {"items": [item.to_dict() for item in self.items], "total": self.total, "limit": self.limit, "offset": self.offset}


@dataclass(frozen=True, slots=True)
class BulkInsertResponse:
    items: list[StoredDocument]
    count: int

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> BulkInsertResponse:
        raw_items = raw.get("items")
        items = [StoredDocument.from_dict(item) for item in raw_items if isinstance(item, dict)] if isinstance(raw_items, list) else []
        return cls(items=items, count=int(raw.get("count", len(items))))

    def to_dict(self) -> dict[str, Any]:
        return {"items": [item.to_dict() for item in self.items], "count": self.count}


@dataclass(frozen=True, slots=True)
class BulkWriteResponse:
    matched: int
    affected: int
    ids: list[str]

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> BulkWriteResponse:
        raw_ids = raw.get("ids")
        ids = [str(item) for item in raw_ids] if isinstance(raw_ids, list) else []
        return cls(
            matched=int(raw.get("matched", 0)),
            affected=int(raw.get("affected", 0)),
            ids=ids,
        )

    def to_dict(self) -> dict[str, Any]:
        return {"matched": self.matched, "affected": self.affected, "ids": list(self.ids)}


@dataclass(frozen=True, slots=True)
class DeletedResponse:
    id: str
    deleted: bool

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> DeletedResponse:
        return cls(id=str(raw.get("id", "")), deleted=bool(raw.get("deleted", False)))

    def to_dict(self) -> dict[str, Any]:
        return {"id": self.id, "deleted": self.deleted}


@dataclass(frozen=True, slots=True)
class AggregateResponse:
    rows: list[dict[str, Any]]
    plan: dict[str, Any] | None = None
    next_cursor: str | None = None

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> AggregateResponse:
        raw_rows = raw.get("rows")
        rows = [dict(row) for row in raw_rows if isinstance(row, dict)] if isinstance(raw_rows, list) else []
        raw_plan = raw.get("plan")
        cursor = raw.get("nextCursor")
        return cls(
            rows=rows,
            plan=dict(raw_plan) if isinstance(raw_plan, dict) else None,
            next_cursor=cursor if isinstance(cursor, str) and cursor else None,
        )

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {"rows": list(self.rows)}
        if self.plan is not None:
            out["plan"] = dict(self.plan)
        if self.next_cursor is not None:
            out["nextCursor"] = self.next_cursor
        return out


@dataclass(frozen=True, slots=True)
class TransactionResultItem:
    op: str
    collection: str
    id: str
    document: StoredDocument | None = None
    updated_at: str | None = None
    missing: bool = False

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> TransactionResultItem:
        return _read_transaction_result(cls, raw)

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {"op": self.op, "collection": self.collection, "id": self.id}
        if self.document is not None:
            out["document"] = self.document.to_dict()
        if self.updated_at is not None:
            out["updatedAt"] = self.updated_at
        if self.missing:
            out["missing"] = True
        return out


_result_slots: Any = TransactionResultItem
_set_result_op = _result_slots.op.__set__
_set_result_collection = _result_slots.collection.__set__
_set_result_id = _result_slots.id.__set__
_set_result_document = _result_slots.document.__set__
_set_result_updated_at = _result_slots.updated_at.__set__
_set_result_missing = _result_slots.missing.__set__


def _read_transaction_result(cls: type[TransactionResultItem], raw: dict[str, Any]) -> TransactionResultItem:
    get = raw.get
    document = get("document")
    updated_at = get("updatedAt")
    result = object.__new__(cls)
    _set_result_op(result, str(get("op", "")))
    _set_result_collection(result, str(get("collection", "")))
    _set_result_id(result, str(get("id", "")))
    _set_result_document(result, _read_document(StoredDocument, document) if isinstance(document, dict) else None)
    _set_result_updated_at(result, updated_at if isinstance(updated_at, str) else None)
    _set_result_missing(result, get("missing") is True)
    return result


@dataclass(frozen=True, slots=True)
class TransactionResponse:
    results: list[TransactionResultItem]

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> TransactionResponse:
        raw_results = raw.get("results")
        items = [_read_transaction_result(TransactionResultItem, item) for item in raw_results if isinstance(item, dict)] if isinstance(raw_results, list) else []
        return cls(results=items)

    def to_dict(self) -> dict[str, Any]:
        return {"results": [item.to_dict() for item in self.results]}


@dataclass(frozen=True, slots=True)
class FieldDefinition:
    name: str
    type: str
    required: bool | None = None
    unique: bool | None = None
    ref_collection: str | None = None
    on_delete: str | None = None
    default_value: str | None = None
    searchable: bool | None = None
    min: float | None = None
    max: float | None = None
    min_length: int | None = None
    max_length: int | None = None
    allowed_values: list[str] | None = None

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> FieldDefinition:
        allowed = raw.get("allowedValues")
        return cls(
            name=str(raw.get("name", "")),
            type=str(raw.get("type", "")),
            required=raw.get("required"),
            unique=raw.get("unique"),
            ref_collection=raw.get("refCollection"),
            on_delete=raw.get("onDelete"),
            default_value=raw.get("defaultValue"),
            searchable=raw.get("searchable"),
            min=raw.get("min"),
            max=raw.get("max"),
            min_length=raw.get("minLength"),
            max_length=raw.get("maxLength"),
            allowed_values=[str(v) for v in allowed] if isinstance(allowed, list) else None,
        )

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {"name": self.name, "type": self.type}
        if self.required is not None:
            out["required"] = self.required
        if self.unique is not None:
            out["unique"] = self.unique
        if self.ref_collection is not None:
            out["refCollection"] = self.ref_collection
        if self.on_delete is not None:
            out["onDelete"] = self.on_delete
        if self.default_value is not None:
            out["defaultValue"] = self.default_value
        if self.searchable is not None:
            out["searchable"] = self.searchable
        if self.min is not None:
            out["min"] = self.min
        if self.max is not None:
            out["max"] = self.max
        if self.min_length is not None:
            out["minLength"] = self.min_length
        if self.max_length is not None:
            out["maxLength"] = self.max_length
        if self.allowed_values is not None:
            out["allowedValues"] = self.allowed_values
        return out


@dataclass(frozen=True, slots=True)
class RelationDefinition:
    name: str
    target_collection: str
    local_field: str
    target_field: str | None = None
    many: bool | None = None

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> RelationDefinition:
        return cls(
            name=str(raw.get("name", "")),
            target_collection=str(raw.get("targetCollection", "")),
            local_field=str(raw.get("localField", "")),
            target_field=raw.get("targetField"),
            many=raw.get("many"),
        )

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {
            "name": self.name,
            "targetCollection": self.target_collection,
            "localField": self.local_field,
        }
        if self.target_field is not None:
            out["targetField"] = self.target_field
        if self.many is not None:
            out["many"] = self.many
        return out


@dataclass(frozen=True, slots=True)
class IndexDefinition:
    name: str
    fields: list[str]
    unique: bool = False

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> IndexDefinition:
        raw_fields = raw.get("fields")
        return cls(
            name=str(raw.get("name", "")),
            fields=[str(f) for f in raw_fields] if isinstance(raw_fields, list) else [],
            unique=bool(raw.get("unique", False)),
        )

    def to_dict(self) -> dict[str, Any]:
        return {"name": self.name, "fields": list(self.fields), "unique": self.unique}


@dataclass(frozen=True, slots=True)
class IndexInfo:
    name: str
    fields: list[str]
    unique: bool
    implicit: bool = False

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> IndexInfo:
        raw_fields = raw.get("fields")
        return cls(
            name=str(raw.get("name", "")),
            fields=[str(f) for f in raw_fields] if isinstance(raw_fields, list) else [],
            unique=bool(raw.get("unique", False)),
            implicit=bool(raw.get("implicit", False)),
        )

    def to_dict(self) -> dict[str, Any]:
        return {
            "name": self.name,
            "fields": list(self.fields),
            "unique": self.unique,
            "implicit": self.implicit,
        }


@dataclass(frozen=True, slots=True)
class CollectionDefinition:
    name: str
    mode: str
    fields: list[FieldDefinition] = field(default_factory=list)
    indexes: list[IndexDefinition] = field(default_factory=list)
    relations: list[RelationDefinition] = field(default_factory=list)

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> CollectionDefinition:
        raw_fields = raw.get("fields")
        raw_indexes = raw.get("indexes")
        raw_relations = raw.get("relations")
        return cls(
            name=str(raw.get("name", "")),
            mode=str(raw.get("mode", "")),
            fields=[FieldDefinition.from_dict(item) for item in raw_fields if isinstance(item, dict)] if isinstance(raw_fields, list) else [],
            indexes=[IndexDefinition.from_dict(item) for item in raw_indexes if isinstance(item, dict)] if isinstance(raw_indexes, list) else [],
            relations=[RelationDefinition.from_dict(item) for item in raw_relations if isinstance(item, dict)] if isinstance(raw_relations, list) else [],
        )

    def to_dict(self) -> dict[str, Any]:
        return {
            "name": self.name,
            "mode": self.mode,
            "fields": [f.to_dict() for f in self.fields],
            "indexes": [i.to_dict() for i in self.indexes],
            "relations": [r.to_dict() for r in self.relations],
        }


@dataclass(frozen=True, slots=True)
class DatabaseInfo:
    id: str
    project_id: str
    name: str
    created_at: str
    regions: list[str] = field(default_factory=list)

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> DatabaseInfo:
        raw_regions = raw.get("regions")
        return cls(
            id=str(raw.get("id", "")),
            project_id=str(raw.get("projectId", "")),
            name=str(raw.get("name", "")),
            created_at=str(raw.get("createdAt", "")),
            regions=[str(r) for r in raw_regions] if isinstance(raw_regions, list) else [],
        )

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {
            "id": self.id,
            "projectId": self.project_id,
            "name": self.name,
            "createdAt": self.created_at,
        }
        if self.regions:
            out["regions"] = list(self.regions)
        return out


@dataclass(frozen=True, slots=True)
class DatabasePage:
    items: list[DatabaseInfo]
    next_cursor: str | None = None

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> DatabasePage:
        raw_items = raw.get("items")
        items = [DatabaseInfo.from_dict(item) for item in raw_items if isinstance(item, dict)] if isinstance(raw_items, list) else []
        cursor = raw.get("nextCursor")
        return cls(
            items=items,
            next_cursor=cursor if isinstance(cursor, str) and cursor else None,
        )

    def to_dict(self) -> dict[str, Any]:
        result: dict[str, Any] = {"items": [item.to_dict() for item in self.items]}
        if self.next_cursor is not None:
            result["nextCursor"] = self.next_cursor
        return result


@dataclass(frozen=True, slots=True)
class DatabaseDetails:
    id: str
    project_id: str
    name: str
    created_at: str
    collection_count: int
    tier: str
    hot: bool
    local_bytes: int
    last_seq: int
    max_hlc: int
    restore_epoch: int
    regions: list[str] = field(default_factory=list)

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> DatabaseDetails:
        raw_regions = raw.get("regions")
        return cls(
            id=str(raw.get("id", "")),
            project_id=str(raw.get("projectId", "")),
            name=str(raw.get("name", "")),
            created_at=str(raw.get("createdAt", "")),
            collection_count=int(raw.get("collectionCount", 0)),
            tier=str(raw.get("tier", "")),
            hot=bool(raw.get("hot", False)),
            local_bytes=int(raw.get("localBytes", 0)),
            last_seq=int(raw.get("lastSeq", 0)),
            max_hlc=int(raw.get("maxHlc", 0)),
            restore_epoch=int(raw.get("restoreEpoch", 0)),
            regions=[str(r) for r in raw_regions] if isinstance(raw_regions, list) else [],
        )

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {
            "id": self.id,
            "projectId": self.project_id,
            "name": self.name,
            "createdAt": self.created_at,
            "collectionCount": self.collection_count,
            "tier": self.tier,
            "hot": self.hot,
            "localBytes": self.local_bytes,
            "lastSeq": self.last_seq,
            "maxHlc": self.max_hlc,
            "restoreEpoch": self.restore_epoch,
        }
        if self.regions:
            out["regions"] = list(self.regions)
        return out
