from __future__ import annotations

import json
import re
from collections.abc import Mapping, Sequence
from typing import Any

from mcp.types import CallToolResult, TextContent
from terrascale.errors import TerraScaleError
from terrascale.paths import validate_segment

from .config import TerraScaleMcpConfig

MAX_FILTER_DEPTH = 8
MAX_FILTER_BYTES = 16384
MAX_SEARCH_QUERY_CHARS = 512
MAX_SELECT_FIELDS = 64
MAX_INCLUDE_RELATIONS = 8
MAX_SORT_FIELDS = 8
MAX_AGGREGATE_GROUP_BY = 8
MAX_AGGREGATE_METRICS = 16
MAX_DOCUMENT_BYTES = 65536
ALLOWED_AGGREGATE_FUNCTIONS: frozenset[str] = frozenset({"count", "sum", "avg", "min", "max"})

_BEARER_RE = re.compile(r"(?i)\bBearer\s+[A-Za-z0-9._~+/=-]+")
_EDGE_TOKEN_RE = re.compile(r"\bv0\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b")
_TS_SECRET_RE = re.compile(r"\bts_(?:live|test|key|sec|sk|tok|pat|adm)_[A-Za-z0-9_-]{8,}\b")


def redact_text(text: str, secrets: Sequence[str]) -> str:
    cleaned = text
    for secret in secrets:
        if secret and len(secret) >= 4:
            cleaned = cleaned.replace(secret, "[REDACTED]")
    cleaned = _BEARER_RE.sub("Bearer [REDACTED]", cleaned)
    cleaned = _EDGE_TOKEN_RE.sub("[REDACTED_TOKEN]", cleaned)
    cleaned = _TS_SECRET_RE.sub("[REDACTED_KEY]", cleaned)
    return cleaned


def sanitize_value(value: Any, secrets: Sequence[str]) -> Any:
    if isinstance(value, str):
        return redact_text(value, secrets)
    if isinstance(value, list):
        return [sanitize_value(item, secrets) for item in value]
    if isinstance(value, dict):
        return {str(k): sanitize_value(v, secrets) for k, v in value.items()}
    return value


def tool_ok(payload: Any, config: TerraScaleMcpConfig) -> CallToolResult:
    sanitized = sanitize_value(payload, config.secrets())
    encoded = json.dumps(sanitized, separators=(",", ":"), ensure_ascii=False)
    size = len(encoded.encode("utf-8"))
    if size > config.max_output_bytes:
        overflow = json.dumps(
            {
                "error": {
                    "code": "output_too_large",
                    "category": "validation",
                    "message": (
                        f"Response size ({size} bytes) exceeds the configured limit "
                        f"({config.max_output_bytes} bytes). Narrow the query using limit, select, or where."
                    ),
                }
            },
            separators=(",", ":"),
            ensure_ascii=False,
        )
        return CallToolResult(content=[TextContent(type="text", text=overflow)], is_error=True)
    return CallToolResult(content=[TextContent(type="text", text=encoded)], is_error=False)


def tool_error(exc: Exception, config: TerraScaleMcpConfig) -> CallToolResult:
    secrets = config.secrets()
    if isinstance(exc, TerraScaleError):
        body: dict[str, Any] = {
            "code": redact_text(exc.code, secrets),
            "category": exc.category,
            "message": redact_text(exc.message, secrets),
            "retryable": exc.retryable,
        }
        if exc.status is not None:
            body["status"] = exc.status
        if exc.request_id:
            body["requestId"] = exc.request_id
    elif isinstance(exc, (ValueError, TypeError)):
        body = {
            "code": "validation_error",
            "category": "validation",
            "message": redact_text(str(exc), secrets),
            "retryable": False,
        }
    else:
        body = {
            "code": "internal_error",
            "category": "unexpected",
            "message": "The tool failed while processing the request.",
            "retryable": False,
        }
    encoded = json.dumps({"error": body}, separators=(",", ":"), ensure_ascii=False)
    return CallToolResult(content=[TextContent(type="text", text=encoded)], is_error=True)


def validate_collection(collection: str, config: TerraScaleMcpConfig) -> str:
    if not isinstance(collection, str) or not collection.strip() or "/" in collection:
        raise ValueError("collection must be a non-empty collection name.")
    validate_segment(collection)
    if config.allowed_collections is not None and collection not in config.allowed_collections:
        raise ValueError(f"Collection {collection!r} is not in the configured allowed collections.")
    return collection


def validate_document_id(document_id: str) -> str:
    if not isinstance(document_id, str) or not document_id or "/" in document_id:
        raise ValueError("document_id must be a non-empty document ID.")
    validate_segment(document_id)
    return document_id


def validate_string_list(values: Sequence[str] | None, label: str, max_len: int) -> list[str] | None:
    if values is None:
        return None
    if not isinstance(values, (list, tuple)):
        raise TypeError(f"{label} must be a list of non-empty strings.")
    if len(values) > max_len:
        raise ValueError(f"{label} accepts at most {max_len} entries.")
    out: list[str] = []
    for item in values:
        if not isinstance(item, str) or not item.strip():
            raise ValueError(f"{label} entries must be non-empty strings.")
        out.append(item.strip())
    return out


def _check_depth(value: Any, depth: int, max_depth: int, label: str) -> None:
    if depth > max_depth:
        raise ValueError(f"{label} exceeds maximum nesting depth of {max_depth}.")
    if isinstance(value, Mapping):
        for child in value.values():
            _check_depth(child, depth + 1, max_depth, label)
    elif isinstance(value, list):
        for child in value:
            _check_depth(child, depth + 1, max_depth, label)


def validate_where(where: Mapping[str, Any] | None) -> dict[str, Any] | None:
    if where is None:
        return None
    if not isinstance(where, Mapping):
        raise TypeError("where must be a JSON object.")
    _check_depth(where, 0, MAX_FILTER_DEPTH, "where")
    encoded = json.dumps(where, separators=(",", ":"), ensure_ascii=False)
    if len(encoded.encode("utf-8")) > MAX_FILTER_BYTES:
        raise ValueError(f"where filter exceeds maximum size of {MAX_FILTER_BYTES} bytes.")
    return dict(where)


def validate_document_object(data: Mapping[str, Any], label: str) -> dict[str, Any]:
    if not isinstance(data, Mapping):
        raise TypeError(f"{label} must be a JSON object.")
    encoded = json.dumps(data, separators=(",", ":"), ensure_ascii=False)
    if len(encoded.encode("utf-8")) > MAX_DOCUMENT_BYTES:
        raise ValueError(f"{label} exceeds maximum size of {MAX_DOCUMENT_BYTES} bytes.")
    return dict(data)


def validate_limit(limit: int | None, default: int, maximum: int) -> int:
    value = default if limit is None else limit
    if isinstance(value, bool) or not isinstance(value, int):
        raise TypeError("limit must be an integer.")
    if value < 1 or value > maximum:
        raise ValueError(f"limit must be between 1 and {maximum}.")
    return value


def validate_offset(offset: int | None) -> int | None:
    if offset is None:
        return None
    if isinstance(offset, bool) or not isinstance(offset, int) or offset < 0:
        raise ValueError("offset must be a non-negative integer.")
    return offset


def validate_sort(sort: Sequence[str] | None) -> list[str] | None:
    return validate_string_list(sort, "sort", MAX_SORT_FIELDS)


def validate_search_query(query: str) -> str:
    if not isinstance(query, str) or not query.strip():
        raise ValueError("query must be a non-empty search string.")
    trimmed = query.strip()
    if len(trimmed) > MAX_SEARCH_QUERY_CHARS:
        raise ValueError(f"query must be at most {MAX_SEARCH_QUERY_CHARS} characters.")
    return trimmed


def validate_metrics(metrics: Sequence[Mapping[str, Any]] | None) -> list[dict[str, Any]] | None:
    if metrics is None:
        return None
    if not isinstance(metrics, (list, tuple)):
        raise TypeError("metrics must be a list of metric objects.")
    if len(metrics) > MAX_AGGREGATE_METRICS:
        raise ValueError(f"metrics accepts at most {MAX_AGGREGATE_METRICS} entries.")
    out: list[dict[str, Any]] = []
    for item in metrics:
        if not isinstance(item, Mapping):
            raise TypeError("Each metric must be a JSON object.")
        alias = item.get("as")
        fn = item.get("function")
        if not isinstance(alias, str) or not alias.strip():
            raise ValueError('Each metric requires a non-empty "as" name.')
        if not isinstance(fn, str) or fn.lower() not in ALLOWED_AGGREGATE_FUNCTIONS:
            raise ValueError('Metric "function" must be one of: count, sum, avg, min, max.')
        entry: dict[str, Any] = {"as": alias.strip(), "function": fn.lower()}
        field_name = item.get("field")
        if field_name is not None:
            if not isinstance(field_name, str) or not field_name.strip():
                raise ValueError('Metric "field" must be a non-empty string when provided.')
            entry["field"] = field_name.strip()
        out.append(entry)
    return out
