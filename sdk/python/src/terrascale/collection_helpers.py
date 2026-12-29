from __future__ import annotations

import re
from collections.abc import Mapping, Sequence
from typing import Any

from .canonical import to_include_spec, to_select_entries, to_sort_specs
from .errors import TerraScaleError
from .filter import FIELD_TYPE_TO_WIRE, ON_DELETE_TO_WIRE, resolve_filter
from .paths import append_segment, append_static, scoped_path
from .vector_search import build_search_vector

MAX_BULK_DOCUMENTS = 10_000
MAX_GET_MANY_IDS = 500
_DOCUMENT_NAME = re.compile(r"[A-Za-z0-9_-]{1,128}")


def can_get_single(keys: Sequence[str], include: Sequence[str] | None, select: Sequence[str] | None) -> bool:
    return (
        len(keys) == 1
        and not include
        and _DOCUMENT_NAME.fullmatch(keys[0]) is not None
        and (not select or (len(select) <= 8 and all(_DOCUMENT_NAME.fullmatch(field) for field in select)))
    )


def validate_document_payload(value: Any, label: str) -> dict[str, Any]:
    if type(value) is dict:
        return value.copy()
    if not isinstance(value, Mapping):
        raise TerraScaleError("invalid", "invalid_document", f"{label} must be a JSON object.")
    return dict(value)


def format_expected_updated_at(value: str | None, name: str = "expected_updated_at") -> str | None:
    if value is None or isinstance(value, str):
        return value
    raise TerraScaleError(
        "invalid",
        "validation_error",
        f"{name} must be the document's updated_at text, unchanged. A datetime cannot hold all its digits.",
    )


def merge_unset_patch(patch: Mapping[str, Any], unset: Sequence[str] | None = None) -> dict[str, Any]:
    body = validate_document_payload(patch, "Update patch")
    existing = body.get("$unset")
    if existing is None and unset is None:
        return body
    if existing is not None and not isinstance(existing, list):
        raise TerraScaleError("invalid", "validation_error", '"$unset" must be an array of field names.')
    if unset is not None and not isinstance(unset, (list, tuple)):
        raise TerraScaleError("invalid", "validation_error", 'The "unset" option must be an array of field names.')
    merged: list[str] = []
    seen: set[str] = set()
    for source in (existing or [], unset or []):
        for entry in source:
            if not isinstance(entry, str) or not entry.strip():
                raise TerraScaleError("invalid", "validation_error", '"$unset" entries must be non-empty field name strings.')
            if entry not in seen:
                seen.add(entry)
                merged.append(entry)
    if merged:
        body["$unset"] = merged
    return body


def joined(values: Sequence[str] | None) -> str | None:
    if not values:
        return None
    return ",".join(values)


def normalize_field_def(name: str, spec: Mapping[str, Any]) -> dict[str, Any]:
    raw_type = str(spec["type"]).lower()
    out: dict[str, Any] = {"name": name, "type": FIELD_TYPE_TO_WIRE.get(raw_type, str(spec["type"]))}
    ref_col = spec.get("refCollection") or spec.get("ref")
    if ref_col is not None:
        out["refCollection"] = str(ref_col)
    if spec.get("onDelete") is not None:
        raw_od = str(spec["onDelete"]).lower()
        out["onDelete"] = ON_DELETE_TO_WIRE.get(raw_od, str(spec["onDelete"]))
    for key in ("required", "unique", "defaultValue", "searchable", "min", "max", "minLength", "maxLength", "allowedValues"):
        if spec.get(key) is not None:
            out[key] = spec[key]
    return out


def normalize_relation_def(name: str, spec: Mapping[str, Any]) -> dict[str, Any]:
    out: dict[str, Any] = {
        "name": name,
        "targetCollection": str(spec["targetCollection"]),
        "localField": str(spec["localField"]),
    }
    if spec.get("targetField") is not None:
        out["targetField"] = str(spec["targetField"])
    if spec.get("many") is not None:
        out["many"] = bool(spec["many"])
    return out


def validate_get_many_ids(ids: Sequence[str]) -> list[str]:
    if not isinstance(ids, (list, tuple)) or len(ids) > MAX_GET_MANY_IDS:
        raise TerraScaleError("invalid", "validation_error", f"get_many accepts up to {MAX_GET_MANY_IDS} non-empty document IDs.")
    out: list[str] = []
    for item in ids:
        if not isinstance(item, str) or not item:
            raise TerraScaleError("invalid", "validation_error", f"get_many accepts up to {MAX_GET_MANY_IDS} non-empty document IDs.")
        out.append(item)
    return out


def validate_bulk_insert_docs(documents: Sequence[Mapping[str, Any]]) -> list[dict[str, Any]]:
    if not isinstance(documents, (list, tuple)):
        raise TerraScaleError("invalid", "validation_error", "Bulk insert documents must be a sequence.")
    if len(documents) == 0:
        raise TerraScaleError("invalid", "validation_error", f"documents must contain between 1 and {MAX_BULK_DOCUMENTS} documents.")
    if len(documents) > MAX_BULK_DOCUMENTS:
        raise TerraScaleError(
            "invalid",
            "validation_error",
            f"bulk_insert accepts at most {MAX_BULK_DOCUMENTS} documents per call; got {len(documents)}.",
        )
    return [validate_document_payload(doc, "Each bulk insert document") for doc in documents]


def build_list_request(
    *,
    where: Mapping[str, Any] | None,
    sort: str | Mapping[str, Any] | Sequence[str | Mapping[str, Any]] | None,
    include: Sequence[str | Mapping[str, Any]] | None,
    select: Sequence[str | Mapping[str, Any]] | None,
    limit: int | None,
    offset: int | None,
    cursor: str | None,
    include_total: bool | None,
) -> dict[str, Any]:
    req: dict[str, Any] = {}
    if where is not None:
        req["where"] = resolve_filter(where)
    sort_specs = to_sort_specs(sort)
    if sort_specs:
        req["sort"] = sort_specs
    if include:
        req["include"] = [to_include_spec(item) for item in include]
    if select:
        req["select"] = to_select_entries(select)
    if limit is not None:
        req["limit"] = limit
    if offset is not None:
        req["offset"] = offset
    if cursor:
        req["cursor"] = cursor
    if include_total is not None:
        req["includeTotal"] = include_total
    return req


def build_search_request(
    query: str,
    *,
    where: Mapping[str, Any] | None,
    include: Sequence[str | Mapping[str, Any]] | None,
    select: Sequence[str] | None,
    limit: int | None,
    offset: int | None,
    include_total: bool | None,
    match: str | None = None,
    languages: Sequence[str] | None = None,
    scores: bool | None = None,
    vector: Mapping[str, Any] | None = None,
    ids_only: bool = False,
) -> dict[str, Any]:
    req: dict[str, Any] = {"query": query}
    if ids_only:
        req["idsOnly"] = True
    if match is not None:
        req["match"] = match
    if languages:
        req["languages"] = list(languages)
    if scores is not None:
        req["scores"] = scores
    if vector is not None:
        req["vector"] = build_search_vector(vector)
    if limit is not None:
        req["limit"] = limit
    if offset is not None:
        req["offset"] = offset
    if where is not None:
        req["where"] = resolve_filter(where)
    if include:
        req["include"] = [to_include_spec(item) for item in include]
    if select:
        req["select"] = list(select)
    if include_total is not None:
        req["includeTotal"] = include_total
    return req


def extract_count(raw: Any) -> int:
    if isinstance(raw, dict):
        count = raw.get("count")
        if isinstance(count, int) and not isinstance(count, bool):
            return count
        if isinstance(count, float) and count.is_integer():
            return int(count)
    raise TerraScaleError("parse", "parse_error", 'Expected a numeric "count" in the count response.')


def unwrap_items(raw: Any) -> list[dict[str, Any]]:
    if isinstance(raw, dict) and isinstance(raw.get("items"), list):
        return [item for item in raw["items"] if isinstance(item, dict)]
    raise TerraScaleError("parse", "parse_error", 'Expected a JSON object with an "items" array.')


class CollectionPaths:
    __slots__ = (
        "project_id",
        "database",
        "name",
        "collections_path",
        "live_path",
        "base_path",
        "documents_path",
        "documents_prefix",
        "query_path",
        "bulk_insert_path",
        "bulk_update_path",
        "bulk_delete_path",
        "aggregate_path",
        "search_path",
        "vector_search_path",
        "count_path",
        "fields_path",
        "fields_prefix",
        "relations_path",
        "relations_prefix",
        "indexes_path",
        "indexes_prefix",
    )

    def __init__(self, project_id: str | None, database: str, name: str) -> None:
        self.project_id = project_id or ""
        self.database = database
        self.name = name
        db_path = scoped_path(project_id, "databases", database)
        self.collections_path = append_static(db_path, "/collections")
        self.live_path = append_static(db_path, "/live")
        self.base_path = append_segment(self.collections_path, name)
        self.documents_path = append_static(self.base_path, "/documents")
        self.documents_prefix = f"{self.documents_path}/"
        self.query_path = append_static(self.base_path, "/query")
        self.bulk_insert_path = append_static(self.base_path, "/bulk/insert")
        self.bulk_update_path = append_static(self.base_path, "/bulk/update")
        self.bulk_delete_path = append_static(self.base_path, "/bulk/delete")
        self.aggregate_path = append_static(self.base_path, "/aggregate")
        self.search_path = append_static(self.base_path, "/search")
        self.vector_search_path = append_static(self.base_path, "/vector-search")
        self.count_path = append_static(self.base_path, "/count")
        self.fields_path = append_static(self.base_path, "/fields")
        self.fields_prefix = f"{self.fields_path}/"
        self.relations_path = append_static(self.base_path, "/relations")
        self.relations_prefix = f"{self.relations_path}/"
        self.indexes_path = append_static(self.base_path, "/indexes")
        self.indexes_prefix = f"{self.indexes_path}/"
