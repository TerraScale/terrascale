from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any, Generic, TypeVar

T = TypeVar("T")


@dataclass(frozen=True)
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


@dataclass(frozen=True)
class CachedReadResult(Generic[T]):
    value: T
    cache: ReadCacheInfo


@dataclass(frozen=True)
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


@dataclass(frozen=True)
class StoredDocument:
    id: str
    created_at: str
    updated_at: str
    data: dict[str, Any]

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> StoredDocument:
        payload = raw.get("data")
        return cls(
            id=str(raw.get("id", "")),
            created_at=str(raw.get("createdAt", "")),
            updated_at=str(raw.get("updatedAt", "")),
            data=dict(payload) if isinstance(payload, dict) else {},
        )

    def to_dict(self) -> dict[str, Any]:
        return {
            "id": self.id,
            "createdAt": self.created_at,
            "updatedAt": self.updated_at,
            "data": self.data,
        }


@dataclass(frozen=True)
class QueryResponse:
    items: list[StoredDocument]
    total: int
    limit: int
    offset: int
    next_cursor: str | None = None

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> QueryResponse:
        raw_items = raw.get("items")
        items = [StoredDocument.from_dict(item) for item in raw_items if isinstance(item, dict)] if isinstance(raw_items, list) else []
        cursor = raw.get("nextCursor")
        return cls(
            items=items,
            total=int(raw.get("total", 0)),
            limit=int(raw.get("limit", 0)),
            offset=int(raw.get("offset", 0)),
            next_cursor=cursor if isinstance(cursor, str) and cursor else None,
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


@dataclass(frozen=True)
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


@dataclass(frozen=True)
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


@dataclass(frozen=True)
class DeletedResponse:
    id: str
    deleted: bool

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> DeletedResponse:
        return cls(id=str(raw.get("id", "")), deleted=bool(raw.get("deleted", False)))

    def to_dict(self) -> dict[str, Any]:
        return {"id": self.id, "deleted": self.deleted}


@dataclass(frozen=True)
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


@dataclass(frozen=True)
class TransactionResultItem:
    op: str
    collection: str
    id: str
    document: StoredDocument | None = None

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> TransactionResultItem:
        raw_doc = raw.get("document")
        return cls(
            op=str(raw.get("op", "")),
            collection=str(raw.get("collection", "")),
            id=str(raw.get("id", "")),
            document=StoredDocument.from_dict(raw_doc) if isinstance(raw_doc, dict) else None,
        )

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {"op": self.op, "collection": self.collection, "id": self.id}
        if self.document is not None:
            out["document"] = self.document.to_dict()
        return out


@dataclass(frozen=True)
class TransactionResponse:
    results: list[TransactionResultItem]

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> TransactionResponse:
        raw_results = raw.get("results")
        items = [TransactionResultItem.from_dict(item) for item in raw_results if isinstance(item, dict)] if isinstance(raw_results, list) else []
        return cls(results=items)

    def to_dict(self) -> dict[str, Any]:
        return {"results": [item.to_dict() for item in self.results]}


@dataclass(frozen=True)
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
        optional: list[tuple[str, Any]] = [
            ("required", self.required),
            ("unique", self.unique),
            ("refCollection", self.ref_collection),
            ("onDelete", self.on_delete),
            ("defaultValue", self.default_value),
            ("searchable", self.searchable),
            ("min", self.min),
            ("max", self.max),
            ("minLength", self.min_length),
            ("maxLength", self.max_length),
            ("allowedValues", self.allowed_values),
        ]
        for key, value in optional:
            if value is not None:
                out[key] = value
        return out


@dataclass(frozen=True)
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


@dataclass(frozen=True)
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


@dataclass(frozen=True)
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


@dataclass(frozen=True)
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


@dataclass(frozen=True)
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


@dataclass(frozen=True)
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


@dataclass(frozen=True)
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
